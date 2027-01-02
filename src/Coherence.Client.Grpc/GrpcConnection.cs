/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net.Security;
using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Topics;

namespace Oracle.Coherence.Client.Grpc;

/// <summary>One negotiated service subchannel. Correlate unary and bounded batch responses by request ID.</summary>
internal sealed partial class GrpcConnection : IAsyncDisposable
{
    private readonly IDisposable? _channel;
    private readonly AsyncDuplexStreamingCall<ProxyRequest, ProxyResponse> _call;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Pending> _pending = new();
    private readonly Channel<long> _outgoing = Channel.CreateUnbounded<long>(new() { SingleReader = true });
    private readonly TimeSpan _timeout;
    private Task _reader = Task.CompletedTask;
    private Task _writer = Task.CompletedTask;
    private Task _heartbeats = Task.CompletedTask;
    private Exception? _failure;
    private bool _disconnected;
    private long _nextId;

    // A bulk read can return at most one row per requested key. A bulk write
    // sends only Complete. Never pass partial results to the caller.
    private sealed class Batch(int limit, bool invoke)
    {
        internal bool IsInvoke => invoke;
        internal List<ProxyResponse> Rows { get; } = new();

        internal bool TryAdd(ProxyResponse response)
        {
            if (Rows.Count >= limit)
            {
                return false;
            }
            Rows.Add(response);
            return true;
        }
    }

    private sealed class Pending(ProxyRequest request, string? mutation, CancellationToken token, Batch? batch,
        TopicCall? topic)
    {
        internal readonly TaskCompletionSource<ProxyResponse> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProxyRequest Request => request;
        internal Batch? Responses => batch;
        internal TopicCall? Topic => topic;
        internal bool Cancelled => token.IsCancellationRequested;
        internal ProxyResponse? Result { get; set; }
        internal bool Dispatched { get; set; }

        internal Exception LostConfirmation(Exception cause)
        {
            if (!Dispatched || mutation == null) return cause;
            return topic != null
                ? new UncertainTopicOperationException(mutation, cause)
                : new UncertainMutationException(mutation, cause);
        }
    }

    private GrpcConnection(ProxyService.ProxyServiceClient client, TimeSpan timeout, IDisposable? channel)
    {
        _timeout = timeout;
        _channel = channel;
        try
        {
            _call = client.subChannel(cancellationToken: _stop.Token);
        }
        catch
        {
            _channel?.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    private static GrpcChannel CreateChannel(Uri endpoint, Action<SslClientAuthenticationOptions>? configureTls)
    {
        if (configureTls == null)
        {
            return GrpcChannel.ForAddress(endpoint);
        }

        var handler = new SocketsHttpHandler();
        try
        {
            configureTls(handler.SslOptions);
            return GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
            {
                HttpHandler = handler,
                DisposeHttpClient = true
            });
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    internal InitResponse Negotiated { get; private set; } = new();
    internal bool IsOpen => Volatile.Read(ref _failure) == null;
    internal bool IsDisconnected => Volatile.Read(ref _disconnected);

    // IDs are meaningful only on the stream that issued them. Java allocates
    // a new proxy on every EnsureCache, even for the same cache name.
    private readonly Dictionary<string, Task<int>> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<int> _destroyed = new();

    internal bool WasDestroyed(int id)
    {
        lock (_gate)
        {
            return _destroyed.Contains(id);
        }
    }

    // Never reuse a destroyed or potentially destroyed ID, even if the
    // server's destruction event hasn't arrived yet.
    internal void ForgetCache(string name, int id)
    {
        lock (_gate)
        {
            if (_ids.TryGetValue(name, out var opening) && opening.IsCompletedSuccessfully && opening.Result == id)
            {
                _ids.Remove(name);
            }
        }
    }

    internal Task<int> EnsureAsync(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_ids.TryGetValue(name, out var opening) || opening.IsFaulted || opening.IsCanceled ||
                (opening.IsCompletedSuccessfully && _destroyed.Contains(opening.Result)))
            {
                _ids[name] = opening = OpenAsync(name);
            }
            // A caller may stop waiting without cancelling a shared acquisition.
            return opening.WaitAsync(token);
        }
    }

    private async Task<int> OpenAsync(string name)
    {
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.EnsureCache,
            Message = Any.Pack(new EnsureCacheRequest { Cache = name })
        };
        return (await RequestAsync(request, _stop.Token).ConfigureAwait(false)).CacheId;
    }

    internal static async Task<GrpcConnection> ConnectAsync(Uri endpoint, InitRequest init,
        TimeSpan timeout, CancellationToken token, Action<SslClientAuthenticationOptions>? configureTls = null)
    {
        token.ThrowIfCancellationRequested();
        return await ConnectAsync(CreateChannel(endpoint, configureTls), init, timeout, token).ConfigureAwait(false);
    }

    /// <summary>Take ownership of a channel and negotiate one service stream.</summary>
    internal static Task<GrpcConnection> ConnectAsync(GrpcChannel channel, InitRequest init,
        TimeSpan timeout, CancellationToken token) =>
        ConnectAsync(new ProxyService.ProxyServiceClient(channel), init, timeout, token, channel);

    internal static async Task<GrpcConnection> ConnectAsync(ProxyService.ProxyServiceClient client,
        InitRequest init, TimeSpan timeout, CancellationToken token, IDisposable? channel = null)
    {
        var connection = new GrpcConnection(client, timeout, channel)
        {
            _topic = init.Protocol == TopicService ? new TopicStream() : null
        };
        try
        {
            // MoveNext can report an HTTP or TLS rejection synchronously. Register
            // Init first so Stop delivers that RPC status to the connecting caller.
            var initializing = connection.SendAsync(new ProxyRequest { Init = init }, null, token);
            connection._reader = connection.ReadAsync();
            connection._writer = connection.WriteAsync();
            var response = await initializing.ConfigureAwait(false);
            var info = response.Init ?? throw new InvalidDataException($"Missing {init.Protocol} initialization response.");
            if (info.ProtocolVersion < init.SupportedProtocolVersion || info.ProtocolVersion > init.ProtocolVersion)
            {
                throw new NotSupportedException($"Unsupported {init.Protocol} version {info.ProtocolVersion}.");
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

    private void RequireSupportedOperation(NamedCacheRequestType type)
    {
        if (type == NamedCacheRequestType.ContinuousAggregation && Negotiated.ProtocolVersion < 2)
        {
            throw new NotSupportedException("Continuous aggregation requires CacheService version 2 or later.");
        }
    }

    internal async Task<NamedCacheResponse> RequestAsync(NamedCacheRequest request,
        CancellationToken token, string? mutation = null)
    {
        RequireSupportedOperation(request.Type);
        var response = await SendAsync(new ProxyRequest { Message = Any.Pack(request) }, mutation, token)
            .ConfigureAwait(false);
        try
        {
            var result = response.Message.Unpack<NamedCacheResponse>();
            // Java v1's response(int, Any) omits cacheId for scalar results.
            // Match the outer request ID and require the expected payload type.
            bool matches = request.Type switch
            {
                NamedCacheRequestType.EnsureCache => result.CacheId > 0,
                NamedCacheRequestType.Invoke =>
                    (result.CacheId == 0 || result.CacheId == request.CacheId) &&
                    result.Message is { } row && row.Is(BinaryKeyAndValue.Descriptor),
                NamedCacheRequestType.IsReady =>
                    (result.CacheId == 0 || result.CacheId == request.CacheId) &&
                    result.Message is { } ready && ready.Is(BoolValue.Descriptor),
                NamedCacheRequestType.Put or NamedCacheRequestType.Remove or
                    NamedCacheRequestType.Aggregate or NamedCacheRequestType.ContinuousAggregation =>
                    (result.CacheId == 0 || result.CacheId == request.CacheId) &&
                    result.Message is { } previous && previous.Is(BytesValue.Descriptor),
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

    internal async Task<IReadOnlyList<ProxyResponse>> RequestBatchAsync(NamedCacheRequest request,
        int limit, CancellationToken token, string? mutation = null)
    {
        RequireSupportedOperation(request.Type);
        var batch = new Batch(limit, request.Type == NamedCacheRequestType.Invoke);
        await SendAsync(new ProxyRequest { Message = Any.Pack(request) }, mutation, token, batch).ConfigureAwait(false);
        return batch.Rows;
    }

    private async Task<ProxyResponse> SendAsync(ProxyRequest request, string? mutation, CancellationToken token,
        Batch? batch = null, TopicCall? topic = null)
    {
        token.ThrowIfCancellationRequested();
        var pending = new Pending(request, mutation, token, batch, topic);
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
                    var failure = pending.LostConfirmation(error);
                    if (failure != error)
                    {
                        throw failure;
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
                    if (pending.Topic != null && _topic!.PrepareDispatch(pending.Topic) is { } rejection)
                    {
                        _pending.Remove(id);
                        pending.Completion.TrySetException(rejection);
                        continue;
                    }
                    pending.Dispatched = true;
                    request = pending.Request;
                }
                await _call.RequestStream.WriteAsync(request, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            Stop(error, disconnected: error is RpcException { StatusCode: StatusCode.Unavailable } or EndOfStreamException);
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
                    if (response.Message != null)
                    {
                        if (_topic != null)
                        {
                            lock (_gate)
                            {
                                _topic.ReceiveEvent(response.Message);
                            }
                        }
                        else
                        {
                            ReceiveEvent(response.Message.Unpack<NamedCacheResponse>());
                        }
                    }
                    continue;
                }
                Receive(response);
            }
            Stop(new EndOfStreamException("The gRPC proxy closed the response stream."), disconnected: true);
        }
        catch (Exception error)
        {
            Stop(error, disconnected: error is RpcException { StatusCode: StatusCode.Unavailable } or EndOfStreamException);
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
                var error = new InvalidOperationException(response.Error.Message);
                // A failed multi-key processor can have committed a subset of its changes.
                pending.Completion.TrySetException(pending.Responses is { IsInvoke: true }
                    ? pending.LostConfirmation(error) : error);
                return;
            }
            if (response.Message != null && pending.Request.Message != null)
            {
                if (pending.Responses is { } batch)
                {
                    if (batch.TryAdd(response))
                    {
                        return;
                    }
                }
                else if (pending.Result == null)
                {
                    if (pending.Topic != null)
                    {
                        // Stamp the reply on the reader, before the next ownership event can run.
                        pending.Topic.AtReply = _topic!.Assignment;
                    }
                    pending.Result = response;
                    return;
                }
                // Extra rows are protocol errors, even before Complete.
            }
            var terminal = response.ResponseCase switch
            {
                ProxyResponse.ResponseOneofCase.Complete when pending.Topic?.AllowsCompletionOnly == true =>
                    pending.Result ?? response,
                ProxyResponse.ResponseOneofCase.Complete => pending.Responses == null ? pending.Result : response,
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

    private void Stop(Exception reason, bool disconnected = false)
    {
        lock (_gate)
        {
            if (_failure != null)
            {
                return;
            }
            // Only the original reader/writer can report a lost transport.
            // A malformed delivery, local cancellation or peer destroy is terminal.
            Volatile.Write(ref _disconnected, disconnected && _topic is not { Retired: true });
            Volatile.Write(ref _failure, reason);
            _outgoing.Writer.TryComplete();
            foreach (var pending in _pending.Values)
            {
                pending.Completion.TrySetException(pending.LostConfirmation(reason));
            }
            _pending.Clear();
            StopListeners(reason);
        }
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop(new ObjectDisposedException(nameof(GrpcConnection)));
        await Task.WhenAll(_reader, _writer, _heartbeats).ConfigureAwait(false);
        _call.Dispose();
        _channel?.Dispose();
        _stop.Dispose();
    }
}
