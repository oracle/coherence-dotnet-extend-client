/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using System.Net.Sockets;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Grpc;
using ClassicCache = Tangosol.Net.INamedCache;

/// <summary>Delay real HTTP/2 responses while an independent Extend client observes the write.</summary>
internal static class LostConfirmation
{
    public static async Task VerifyAsync(Uri endpoint, ClassicCache classic, string name)
    {
        foreach (string fault in new[] { "cancel", "deadline", "disconnect", "dispose", "close-reconnect" })
        {
            await VerifyOneAsync(endpoint, classic, name, fault);
        }
    }

    private static async Task VerifyOneAsync(Uri endpoint, ClassicCache classic, string name, string fault)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"http://{listener.LocalEndpoint}");
        var connecting = Coherence.CreateBuilder().UseGrpc(uri, o =>
            o.RequestTimeout = TimeSpan.FromSeconds(fault == "deadline" ? 2 : 10)).ConnectAsync(token);
        using var client = await listener.AcceptTcpClientAsync(token);
        using var proxy = new TcpClient();
        await proxy.ConnectAsync(IPAddress.Loopback, endpoint.Port, token);
        var downstream = client.GetStream();
        var upstream = proxy.GetStream();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = downstream.CopyToAsync(upstream, token);
        var responses = ForwardAsync(upstream, downstream, hold.Task, resume.Task, token);
        string key = Guid.NewGuid().ToString();
        try
        {
            await using var session = await connecting;
            var cache = await session.GetCacheAsync<string, string>(name, token);
            using var caller = new CancellationTokenSource();
            hold.SetResult();
            var write = cache.PutAsync(key, "sent", caller.Token);
            while (!"sent".Equals(classic[key]))
            {
                await Task.Delay(20, token);
            }
            classic[key] = "later";
            if (fault == "cancel")
            {
                caller.Cancel();
            }
            else if (fault == "dispose")
            {
                await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask()).WaitAsync(token);
            }
            else if (fault is "disconnect" or "close-reconnect")
            {
                client.Dispose();
            }

            try
            {
                await write.WaitAsync(token);
                throw new InvalidDataException("An unconfirmed mutation reported success.");
            }
            catch (UncertainMutationException e) when (fault switch
            {
                "cancel" => e.InnerException is OperationCanceledException,
                "deadline" => e.InnerException is TimeoutException,
                _ => true
            })
            {
                Console.WriteLine($"Uncertain gRPC write after {fault}.");
            }

            resume.SetResult();
            if (fault is "disconnect" or "close-reconnect")
            {
                await CheckRecoveryAsync(listener, endpoint, session, cache, key, fault == "close-reconnect", token);
            }
            else if (fault != "dispose" && (await cache.GetAsync(key, token)).Value != "later")
            {
                throw new InvalidDataException("A late confirmation interfered with a newer request.");
            }
            if (!"later".Equals(classic[key]))
            {
                throw new InvalidDataException("The provider replayed an unconfirmed write.");
            }
        }
        finally
        {
            await limit.CancelAsync();
            await Task.WhenAll(requests, responses).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            classic.Remove(key);
        }
    }

    private static async Task CheckRecoveryAsync(TcpListener listener, Uri endpoint, ICoherenceSession session,
        INamedCache<string, string> cache, string key, bool close, CancellationToken token)
    {
        // No response to the new handshake until all callers are waiting.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = cache.GetAsync(key, caller.Token);
        var reads = Enumerable.Range(0, 16).Select(_ => cache.GetAsync(key, token)).ToArray();
        using var replacement = await listener.AcceptTcpClientAsync(token);
        caller.Cancel();
        try
        {
            await cancelled;
            throw new InvalidDataException("A cancelled caller did not stop waiting for the new stream.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

        if (close)
        {
            await session.DisposeAsync().AsTask().WaitAsync(token);
            foreach (var read in reads)
            {
                try
                {
                    await read;
                    throw new InvalidDataException("A read succeeded after closing during negotiation.");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            Console.WriteLine("Session disposal cancelled a shared reconnect.");
            return;
        }

        using var proxy = new TcpClient();
        await proxy.ConnectAsync(IPAddress.Loopback, endpoint.Port, token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var up = replacement.GetStream().CopyToAsync(proxy.GetStream(), stop.Token);
        var down = proxy.GetStream().CopyToAsync(replacement.GetStream(), stop.Token);
        try
        {
            var results = await Task.WhenAll(reads).WaitAsync(token);
            if (listener.Pending() || results.Any(value => !value.Found || value.Value != "later"))
            {
                throw new InvalidDataException("Concurrent reads did not share one replacement connection.");
            }
            Console.WriteLine("Same handle recovered on one new stream without replay.");
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(up, down).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task ForwardAsync(NetworkStream from, NetworkStream to, Task hold, Task resume,
        CancellationToken token)
    {
        var bytes = new byte[8192];
        int count;
        while ((count = await from.ReadAsync(bytes, token)) > 0)
        {
            if (hold.IsCompleted)
            {
                await resume.WaitAsync(token);
            }
            await to.WriteAsync(bytes.AsMemory(0, count), token);
        }
    }
}
