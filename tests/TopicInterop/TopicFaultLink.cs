/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using System.Net.Sockets;

namespace TopicInterop;

// Loopback only. Hold replies from a local test member without decoding the
// protocol, then drop all of this test session's existing connections.
internal sealed class TopicFaultLink : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _target;
    private CancellationTokenSource _stop = new();
    private Task _running;
    private volatile bool _hold;

    internal TopicFaultLink(bool grpc)
    {
        _target = grpc ? 18946 : 18945;
        _listener.Start();
        _running = AcceptAsync(_stop.Token);
    }

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal void HoldReplies() => _hold = true;

    internal async Task DropConnectionsAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _stop.Dispose();
        _stop = new();
        _hold = false;
        _running = AcceptAsync(_stop.Token);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                connections.Add(ForwardAsync(client, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(connections);
        }
    }

    private async Task ForwardAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var server = new TcpClient())
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                await server.ConnectAsync(IPAddress.Loopback, _target, token);
                var remote = server.GetStream();
                var local = client.GetStream();
                var requests = local.CopyToAsync(remote, lifetime.Token);
                var replies = CopyRepliesAsync(remote, local, lifetime.Token);
                await Task.WhenAny(requests, replies);
                await lifetime.CancelAsync();
                await Task.WhenAll(requests, replies);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            // A peer can reset its end during normal channel teardown, including
            // before the listener stops accepting replacement connections.
            catch (IOException error) when (token.IsCancellationRequested ||
                error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { }
        }
    }

    private async Task CopyRepliesAsync(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            if (_hold)
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync();
            await _running;
        }
        finally
        {
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
