/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Views;

namespace ClientChecks;

// Shared by the six-line Extend suite and both directions of the gRPC interop suite.
internal static class CacheEventChecks
{
    internal static async Task VerifyAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        string name = $"dist-typed-events-{Guid.NewGuid():N}";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        var cache = await observer.GetCacheAsync<string, string?>(name, token);
        var peer = await writer.GetCacheAsync<string, string?>(name, token);
        const string key = "entry";
        await using var slow = await cache.SubscribeAsync(1, token);
        await using var live = await cache.SubscribeAsync(8, token);
        await using var events = live.ReadAllAsync(token).GetAsyncEnumerator();
        async Task ExpectAsync(CacheEventKind kind, CacheValue<string?> before, CacheValue<string?> after,
            bool expired = false)
        {
            var expected = new CacheEvent<string, string?>(kind, key, before, after, expired, expired);
            if (!await events.MoveNextAsync() || events.Current != expected)
            {
                throw new InvalidDataException($"Expected {expected}, received {events.Current}.");
            }
        }

        // Read only once the other subscriber has overflowed. A stalled reader
        // must never block the next proxy response or another subscriber.
        await peer.PutAsync(key, null, token);
        await peer.PutAsync(key, "value", token);
        await peer.RemoveAsync(key, token);
        await ExpectGapAsync(slow.Completion, "overflow", token);
        await using var overflowed = slow.ReadAllAsync(token).GetAsyncEnumerator();
        await ExpectGapAsync(overflowed.MoveNextAsync().AsTask(), "overflow", token);
        await slow.DisposeAsync();
        await ExpectAsync(CacheEventKind.Inserted, default, new(true, null));
        await ExpectAsync(CacheEventKind.Updated, new(true, null), new(true, "value"));
        await ExpectAsync(CacheEventKind.Deleted, new(true, "value"), default);

        await peer.PutWithExpiryAsync(key, "brief", TimeSpan.FromMilliseconds(250), token);
        await ExpectAsync(CacheEventKind.Inserted, default, new(true, "brief"));
        while ((await peer.GetAsync(key, token)).Found)
        {
            await Task.Delay(50, token);
        }
        await ExpectAsync(CacheEventKind.Deleted, new(true, "brief"), default, expired: true);

        var reading = events.MoveNextAsync().AsTask();
        await cache.ReleaseAsync(token);
        await live.Completion.WaitAsync(token);
        if (await reading.WaitAsync(token))
        {
            throw new InvalidDataException("A released cache continued delivering events.");
        }

        // Removing an old subscription cannot detach the replacement even if
        // the provider reused its server-side cache ID.
        var replacement = await observer.GetCacheAsync<string, string?>(name, token);
        await using var next = await replacement.SubscribeAsync(cancellationToken: token);
        await live.DisposeAsync();
        await peer.PutAsync(key, "later", token);
        await using var current = next.ReadAllAsync(token).GetAsyncEnumerator();
        if (!await current.MoveNextAsync() || current.Current.NewValue.Value != "later")
        {
            throw new InvalidDataException("A stale release interfered with the replacement listener.");
        }
        await peer.TruncateAsync(token);
        await ExpectGapAsync(next.Completion, "truncated", token);
        await using var final = await replacement.SubscribeAsync(cancellationToken: token);
        await next.DisposeAsync();
        await peer.DestroyAsync(token);
        await ExpectGapAsync(final.Completion, null, token);
        await replacement.ReleaseAsync(token);
        await peer.ReleaseAsync(token);
        Console.WriteLine("Verified typed entry events, expiry, overflow, release, truncate and destroy.");
        await VerifyNearCacheAsync(observer, writer, token);
    }

    private static async Task VerifyNearCacheAsync(ICoherenceSession observer, ICoherenceSession writer,
        CancellationToken token)
    {
        string name = $"dist-near-{Guid.NewGuid():N}";
        await using var cache = await observer.GetCacheAsync<string, string?>(name, token);
        await using var peer = await writer.GetCacheAsync<string, string?>(name, token);
        await using var near = await cache.OpenNearCacheAsync(2, cancellationToken: token);
        const string key = "entry";
        async Task ExpectAsync(CacheValue<string?> expected)
        {
            while (await near.GetAsync(key, token) != expected)
            {
                await Task.Delay(10, token);
            }
        }

        await ExpectAsync(default);
        await peer.PutAsync(key, null, token);
        await ExpectAsync(new(true, null));
        await peer.PutAsync(key, "value", token);
        await ExpectAsync(new(true, "value"));
        await peer.RemoveAsync(key, token);
        await ExpectAsync(default);
        await peer.PutWithExpiryAsync(key, "brief", TimeSpan.FromSeconds(1), token);
        await ExpectAsync(new(true, "brief"));
        while ((await peer.GetAsync(key, token)).Found)
        {
            await Task.Delay(50, token);
        }
        await ExpectAsync(default);
        await peer.PutAsync(key, "before truncate", token);
        await ExpectAsync(new(true, "before truncate"));
        await peer.TruncateAsync(token);
        await ExpectGapAsync(near.Completion, "truncated", token);
        await ExpectGapAsync(near.GetAsync(key, token), null, token);
        await using var fresh = await cache.OpenNearCacheAsync(2, cancellationToken: token);
        if ((await fresh.GetAsync(key, token)).Found)
        {
            throw new InvalidDataException("A reopened near cache reused data from before truncation.");
        }
        Console.WriteLine("Verified near cache invalidation, null, expiry and recovery after truncate.");
    }

    private static async Task ExpectGapAsync(Task operation, string? message, CancellationToken token)
    {
        try
        {
            await operation.WaitAsync(token);
        }
        catch (IOException e) when (message == null || e.Message.Contains(message, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        throw new InvalidDataException($"The subscription failed to report a gap ({message}).");
    }
}
