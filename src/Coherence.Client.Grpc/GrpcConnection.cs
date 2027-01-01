/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Oracle.Coherence.Client.Grpc.Protocol;

namespace Oracle.Coherence.Client.Grpc;

/// <summary>One CacheService subchannel. Each operation expects at most one data frame.</summary>
internal sealed class GrpcConnection : IAsyncDisposable
{
    private readonly GrpcChannel _channel;
    private readonly AsyncDuplexStreamingCall<ProxyRequest, ProxyResponse> _call;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Pending> _pending = new();
    private readonly Channel<long> _outgoing = Channel.CreateUnbounded<long>(new() { SingleReader = true });
    private readonly TimeSpan _timeout;
    private readonly Task _reader;
    private readonly Task _writer;
    private Task _heartbeats = Task.CompletedTask;
    private Exception? _failure;
    private long _nextId;

    private sealed class Pending(ProxyRequest request, string? mutation, CancellationToken token)
    {
        internal readonly TaskCompletionSource<ProxyResponse> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProxyRequest Request => request;
        internal bool Cancelled => token.IsCancellationRequested;
        internal ProxyResponse? Result { get; set; }
        internal bool Dispatched { get; set; }

        internal Exception LostConfirmation(Exception cause) =>
            Dispatched && mutation != null ? new UncertainMutationException(mutation, cause) : cause;
    }

    private GrpcConnection(Uri endpoint, TimeSpan timeout)
    {
        _timeout = timeout;
        _channel = GrpcChannel.ForAddress(endpoint);
        try
        {
            _call = new ProxyService.ProxyServiceClient(_channel).subChannel(cancellationToken: _stop.Token);
        }
        catch
        {
            _channel.Dispose();
            _stop.Dispose();
            throw;
        }
        _reader = ReadAsync();
        _writer = WriteAsync();
    }

    internal InitResponse Negotiated { get; private set; } = new();
    internal event Action<int>? Destroyed;

    internal static async Task<GrpcConnection> ConnectAsync(Uri endpoint, InitRequest init,
        TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = new GrpcConnection(endpoint, timeout);
        try
        {
            var response = await connection.SendAsync(new ProxyRequest { Init = init }, null, token).ConfigureAwait(false);
            var info = response.Init ?? throw new InvalidDataException("Missing CacheService initialization response.");
            if (info.ProtocolVersion < init.SupportedProtocolVersion || info.ProtocolVersion > init.ProtocolVersion)
            {
                throw new NotSupportedException($"Unsupported CacheService version {info.ProtocolVersion}.");
            }
            connection.Negotiated = info;
            await connection.PingAsync(token).ConfigureAwait(false);
            connection._heartbeats = connection.HeartbeatAsync(TimeSpan.FromMilliseconds(init.Heartbeat));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<NamedCacheResponse> RequestAsync(NamedCacheRequest request,
        CancellationToken token, string? mutation = null)
    {
        var response = await SendAsync(new ProxyRequest { Message = Any.Pack(request) }, mutation, token)
            .ConfigureAwait(false);
        try
        {
            var result = response.Message.Unpack<NamedCacheResponse>();
            // Java's v1 complete(Binary, ...) sends the old value for Put and
            // Remove without setting cacheId. The outer request ID is authoritative.
            bool matches = request.Type switch
            {
                NamedCacheRequestType.EnsureCache => result.CacheId > 0,
                NamedCacheRequestType.Put or NamedCacheRequestType.Remove =>
                    (result.CacheId == 0 || result.CacheId == request.CacheId) &&
                    result.Message?.Is(BytesValue.Descriptor) == true,
                _ => result.CacheId == request.CacheId
            };
            if (result.Type != ResponseType.Message || !matches)
            {
                throw new InvalidDataException("Unexpected cache response type or cache ID.");
            }
            return result;
        }
        catch (Exception error) when (mutation != null)
        {
            throw new UncertainMutationException(mutation, error);
        }
    }

    private async Task<ProxyResponse> SendAsync(ProxyRequest request, string? mutation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = new Pending(request, mutation, token);
        lock (_gate)
        {
            if (_failure != null)
            {
                throw new IOException("The gRPC session is closed.", _failure);
            }
            request.Id = ++_nextId;
            _pending.Add(request.Id, pending);
            _outgoing.Writer.TryWrite(request.Id);
        }

        try
        {
            return await pending.Completion.Task.WaitAsync(_timeout, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            // A simultaneous response may have already won the race.
            lock (_gate)
            {
                if (_pending.Remove(request.Id))
                {
                    if (pending.LostConfirmation(error) is UncertainMutationException uncertain)
                    {
                        throw uncertain;
                    }
                    throw;
                }
            }
            return await pending.Completion.Task.ConfigureAwait(false);
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            // gRPC permits only one writer. Cancelled queue entries carry no payload.
            await foreach (long id in _outgoing.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                ProxyRequest request;
                lock (_gate)
                {
                    if (!_pending.TryGetValue(id, out var pending) || pending.Cancelled)
                    {
                        continue;
                    }
                    pending.Dispatched = true;
                    request = pending.Request;
                }
                await _call.RequestStream.WriteAsync(request).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            Stop(error);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _call.ResponseStream.MoveNext(_stop.Token).ConfigureAwait(false))
            {
                var response = _call.ResponseStream.Current;
                if (response.Id == 0)
                {
                    if (response.Message?.Unpack<NamedCacheResponse>() is { Type: ResponseType.Destroyed } destroyed)
                    {
                        Destroyed?.Invoke(destroyed.CacheId);
                    }
                    continue;
                }
                Receive(response);
            }
            Stop(new EndOfStreamException("The gRPC proxy closed the response stream."));
        }
        catch (Exception error)
        {
            Stop(error);
        }
    }

    private void Receive(ProxyResponse response)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(response.Id, out var pending))
            {
                return; // Late frame for an operation that already ended.
            }
            if (response.Error != null)
            {
                _pending.Remove(response.Id);
                pending.Completion.TrySetException(new InvalidOperationException(response.Error.Message));
                return;
            }
            if (response.Message != null && pending.Request.Message != null && pending.Result == null)
            {
                // Wait for Complete before publishing a cache result.
                pending.Result = response;
                return;
            }
            var terminal = response.ResponseCase switch
            {
                ProxyResponse.ResponseOneofCase.Complete => pending.Result,
                ProxyResponse.ResponseOneofCase.Init when pending.Request.Init != null => response,
                ProxyResponse.ResponseOneofCase.Heartbeat when pending.Request.Heartbeat != null => response,
                _ => null
            };
            _pending.Remove(response.Id);
            if (terminal == null)
            {
                pending.Completion.TrySetException(pending.LostConfirmation(
                    new InvalidDataException("Unexpected gRPC response sequence.")));
                return;
            }
            pending.Completion.TrySetResult(terminal);
        }
    }

    internal Task PingAsync(CancellationToken token) => SendAsync(new ProxyRequest
    {
        Heartbeat = new HeartbeatMessage { Ack = true, Uuid = Negotiated.Uuid }
    }, null, token);

    private async Task HeartbeatAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                await PingAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            Stop(error);
        }
    }

    private void Stop(Exception reason)
    {
        lock (_gate)
        {
            if (_failure != null)
            {
                return;
            }
            _failure = reason;
            _outgoing.Writer.TryComplete();
            foreach (var pending in _pending.Values)
            {
                pending.Completion.TrySetException(pending.LostConfirmation(reason));
            }
            _pending.Clear();
        }
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop(new ObjectDisposedException(nameof(GrpcConnection)));
        await Task.WhenAll(_reader, _writer, _heartbeats).ConfigureAwait(false);
        _call.Dispose();
        _channel.Dispose();
        _stop.Dispose();
    }
}
