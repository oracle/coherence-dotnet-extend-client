/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Client.Views;
using ClassicCache = Tangosol.Net.INamedCache;

namespace GrpcInterop;

/// <summary>Delay real HTTP/2 responses while an independent Extend client observes the write.</summary>
internal static class LostConfirmation
{
    private const string CloseReconnect = "close-reconnect";
    private const string Later = "later";

    public static async Task VerifyAsync(Uri endpoint, ClassicCache classic, string name,
        Action<SslClientAuthenticationOptions> tls)
    {
        string[] faults = ["cancel", "deadline", "disconnect", "dispose", CloseReconnect,
            "batch", "conditional", "processor", "processor-batch"];
        foreach (string fault in faults)
        {
            await VerifyOneAsync(endpoint, classic, name, fault, tls);
        }
    }

    private static async Task VerifyOneAsync(Uri endpoint, ClassicCache classic, string name, string fault,
        Action<SslClientAuthenticationOptions> tls)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Relay the encrypted stream unchanged. The endpoint and trust policy
        // are the same as the direct mutual TLS test, only the port changes.
        var uri = new UriBuilder(endpoint) { Port = ((IPEndPoint)listener.LocalEndpoint).Port }.Uri;
        var connecting = Coherence.CreateBuilder().UseGrpc(uri, options =>
        {
            options.ConfigureTls = tls;
            options.RequestTimeout = TimeSpan.FromSeconds(fault == "deadline" ? 2 : 10);
        }).ConnectAsync(token);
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
        var session = await connecting;
        Task? closing = null;
        Task CloseAsync() => closing ??= session.DisposeAsync().AsTask();
        try
        {
            if (fault is "processor" or "processor-batch")
            {
                var numbers = await session.GetCacheAsync<string, long>(name, token);
                classic[key] = 40L;
                using var cancellation = new CancellationTokenSource();
                hold.SetResult();
                Task increment = fault == "processor-batch"
                    ? numbers.InvokeAllAsync([key, key + "-missing"], Processors.Increment(2), cancellation.Token)
                    : numbers.InvokeAsync(key, Processors.Increment(2), cancellation.Token);
                while (!42L.Equals(classic[key]))
                {
                    await Task.Delay(20, token);
                }
                await cancellation.CancelAsync();
                try
                {
                    await increment.WaitAsync(token);
                    throw new InvalidDataException("An unconfirmed increment reported success.");
                }
                catch (UncertainMutationException e) when (e.InnerException is OperationCanceledException)
                {
                    Console.WriteLine($"Uncertain gRPC write after {fault} cancellation.");
                }
                classic[key] = 50L;
                resume.SetResult();
                if (await numbers.GetAsync(key, token) != new CacheValue<long>(true, 50L))
                {
                    throw new InvalidDataException("Late processor reply or replay changed the observed value.");
                }
                return;
            }
            var cache = await session.GetCacheAsync<string, string>(name, token);
            await using var subscription = fault is "disconnect" or "dispose"
                ? await cache.SubscribeAsync(cancellationToken: token) : null;
            await using var view = fault == "disconnect"
                ? await cache.OpenRecoveringQueryAsync(Filters.Always<string>(), 2, maxRecoveries: 1,
                    cancellationToken: token) : null;
            using var caller = new CancellationTokenSource();
            hold.SetResult();
            Task write = fault switch
            {
                "batch" => cache.PutAllAsync(new Dictionary<string, string> { [key] = "sent" }, caller.Token),
                "conditional" => cache.TryAddAsync(key, "sent", caller.Token),
                _ => cache.PutAsync(key, "sent", caller.Token)
            };
            while (!"sent".Equals(classic[key]))
            {
                await Task.Delay(20, token);
            }
            classic[key] = Later;
            if (fault is "cancel" or "batch" or "conditional")
            {
                await caller.CancelAsync();
            }
            else if (fault == "dispose")
            {
                await CloseAsync().WaitAsync(token);
                await subscription!.Completion.WaitAsync(token);
            }
            else if (fault is "disconnect" or CloseReconnect)
            {
                client.Client.Shutdown(SocketShutdown.Both);
            }

            try
            {
                await write.WaitAsync(token);
                throw new InvalidDataException("An unconfirmed mutation reported success.");
            }
            catch (UncertainMutationException e) when (fault switch
            {
                "cancel" or "batch" or "conditional" => e.InnerException is OperationCanceledException,
                "deadline" => e.InnerException is TimeoutException,
                _ => true
            })
            {
                Console.WriteLine($"Uncertain gRPC write after {fault}.");
            }

            resume.SetResult();
            if (fault is "disconnect" or CloseReconnect)
            {
                if (subscription != null)
                {
                    var ended = subscription.Completion;
                    await ended.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (ended.Exception?.InnerException is not IOException)
                    {
                        throw new InvalidDataException("The listener did not report a lost stream.");
                    }
                    Console.WriteLine("A broken gRPC stream terminated its previous listener.");
                }
                await CheckRecoveryAsync(listener, endpoint, cache, key, view,
                    fault == CloseReconnect ? CloseAsync : null, token);
            }
            else if (fault != "dispose" && (await cache.GetAsync(key, token)).Value != Later)
            {
                throw new InvalidDataException("A late confirmation interfered with a newer request.");
            }
            if (!Later.Equals(classic[key]))
            {
                throw new InvalidDataException("The provider replayed an unconfirmed write.");
            }
        }
        finally
        {
            await limit.CancelAsync();
            await Task.WhenAll(requests, responses).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await CloseAsync();
            classic.Remove(key);
        }
    }

    private static async Task CheckRecoveryAsync(TcpListener listener, Uri endpoint,
        INamedCache<string, string> cache, string key, RecoveringQueryView<string, string>? view,
        Func<Task>? close, CancellationToken token)
    {
        // No response to the new handshake until all callers are waiting.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = cache.GetAsync(key, caller.Token);
        var reads = Enumerable.Range(0, 16).Select(_ => cache.GetAsync(key, token)).ToArray();
        using var replacement = await listener.AcceptTcpClientAsync(token);
        var snapshot = view?.GetSnapshotAsync(token);
        if (view?.IsReady == true || snapshot?.IsCompleted == true)
        {
            throw new InvalidDataException("A disconnected view returned stale rows during the new handshake.");
        }
        await caller.CancelAsync();
        await ((Task)cancelled).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!cancelled.IsCanceled || token.IsCancellationRequested)
        {
            throw new InvalidDataException("A cancelled caller did not stop waiting for the new stream.");
        }

        if (close != null)
        {
            await close().WaitAsync(token);
            await ((Task)Task.WhenAll(reads)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (token.IsCancellationRequested || reads.Any(read => !read.IsCanceled))
            {
                throw new InvalidDataException("Session disposal did not cancel every pending read.");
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
            if (listener.Pending() || results.Any(value => !value.Found || value.Value != Later))
            {
                throw new InvalidDataException("Concurrent reads did not share one replacement connection.");
            }
            if (view != null)
            {
                var current = (await snapshot!.WaitAsync(token)).Single();
                if (current.Key != key || current.Value != Later || view.RecoveryCount != 1)
                {
                    throw new InvalidDataException("Recovery failed to rebuild after an unconfirmed write.");
                }
                await view.DisposeAsync();
                Console.WriteLine("Rebuilt a query view after gRPC disconnect without write replay.");
            }
            await using var live = await cache.SubscribeAsync(cancellationToken: token);
            await using var events = live.ReadAllAsync(token).GetAsyncEnumerator(CancellationToken.None);
            var marker = Guid.NewGuid().ToString();
            await cache.PutAsync(marker, "new", token);
            if (!await events.MoveNextAsync() || events.Current.Key != marker)
            {
                throw new InvalidDataException("Expected a fresh event after explicit resubscription.");
            }
            await cache.RemoveAsync(marker, token);
            Console.WriteLine("Same handle recovered on one new stream without replay and resubscribed.");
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
