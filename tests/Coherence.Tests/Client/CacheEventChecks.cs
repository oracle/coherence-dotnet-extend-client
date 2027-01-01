/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Views;
using Oracle.Coherence.Client.Query;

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
        await VerifyPrimingAsync(observer, writer);
        await VerifySelectionAsync(observer, writer);
        await VerifyNullViewsAsync(observer, writer);
        await VerifyViewsAsync(observer, writer);
        await VerifyRecoveryAsync(observer, writer);
    }

    private static async Task VerifyRecoveryAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string name = $"dist-recover-{Guid.NewGuid():N}";
        await using var cache = await observer.GetCacheAsync<int, long>(name, token);
        await using var peer = await writer.GetCacheAsync<int, long>(name, token);
        await peer.PutAsync(1, 10L, token);
        await peer.PutAsync(2, 8L, token);
        await using var stale = await cache.SubscribeAsync(cancellationToken: token);
        await using var view = await cache.OpenRecoveringQueryAsync(
            Extractors.Identity<long>().AtLeast(10L), maxResults: 3, maxRecoveries: 2,
            comparison: (a, b) => b.Value.CompareTo(a.Value), cancellationToken: token);
        if (!view.IsReady || (await view.GetSnapshotAsync(token)).Single().Key != 1)
        {
            throw new InvalidDataException("Missing initial filtered snapshot.");
        }

        await peer.TruncateAsync(token);
        await ExpectGapAsync(stale.Completion, "truncated", token);
        while (view.RecoveryCount == 0 && !view.Completion.IsCompleted)
        {
            await Task.Delay(10, token);
        }
        if ((await view.GetSnapshotAsync(token)).Count != 0 || view.RecoveryCount != 1)
        {
            throw new InvalidDataException("The recovering view retained the pre-truncate snapshot.");
        }
        await using var current = await cache.SubscribeAsync(cancellationToken: token);
        await stale.DisposeAsync();
        await using var changes = current.ReadAllAsync(token).GetAsyncEnumerator();
        foreach (var key in new[] { 3, 5, 4 })
        {
            await peer.PutAsync(key, key == 5 ? 9L : key * 10L, token);
            if (!await changes.MoveNextAsync() || changes.Current.Key != key)
            {
                throw new InvalidDataException("The old listener detached its replacement.");
            }
        }
        var rows = await view.GetSnapshotAsync(token);
        if (!rows.Select(e => e.Key).SequenceEqual(new[] { 4, 3 }))
        {
            throw new InvalidDataException("The rebuilt view lost its ordering or filter.");
        }

        await peer.DestroyAsync(token);
        await ExpectGapAsync(current.Completion, null, token);
        await ExpectGapAsync(view.Completion, null, token);
        if (view.IsReady || view.RecoveryCount != 1)
        {
            throw new InvalidDataException("The view attempted to recreate a destroyed cache.");
        }
        Console.WriteLine("Verified automatic query rebuild, registration isolation and terminal destruction.");
    }

    private static async Task VerifyViewsAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string name = $"dist-watch-{Guid.NewGuid():N}";
        var cache = await observer.GetCacheAsync<int, long>(name, token);
        var peer = await writer.GetCacheAsync<int, long>(name, token);
        var query = cache.WatchQueryAsync(Extractors.Identity<long>().AtLeast(10L), 3,
            (a, b) => b.Value.CompareTo(a.Value), cancellationToken: token);
        await peer.PutAsync(1, 10L, token);
        await peer.PutAsync(2, 8L, token);
        await using (var view = query.GetAsyncEnumerator())
        {
            async Task ExpectAsync(params int[] keys)
            {
                if (!await view.MoveNextAsync() || !view.Current.Select(e => e.Key).SequenceEqual(keys))
                {
                    throw new InvalidDataException("Ordered view has incorrect membership or ordering.");
                }
            }
            await ExpectAsync(1);
            await peer.PutAsync(2, 12L, token);
            await ExpectAsync(2, 1);
            await peer.PutAsync(1, 14L, token);
            await ExpectAsync(1, 2);
            await peer.PutAsync(1, 9L, token);
            await ExpectAsync(2);
            await peer.RemoveAsync(2, token);
            await ExpectAsync();
            var next = view.MoveNextAsync().AsTask();
            await peer.TruncateAsync(token);
            await ExpectGapAsync(next, "truncated", token);
        }

        await peer.PutAsync(3, 30L, token);
        await using var rebuilt = query.GetAsyncEnumerator();
        if (!await rebuilt.MoveNextAsync() || rebuilt.Current.Single().Key != 3)
        {
            throw new InvalidDataException("Reopened query did not rebuild from the current server data.");
        }
        await peer.ClearAsync(token);
        Console.WriteLine("Verified ordered query views, filter changes, truncate and fresh rebuild.");
    }

    private static async Task VerifyPrimingAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        string name = $"dist-prime-{Guid.NewGuid():N}";
        await using var cache = await observer.GetCacheAsync<string, string?>(name, token);
        await using var peer = await writer.GetCacheAsync<string, string?>(name, token);
        const string key = "selected";
        await peer.PutAsync(key, "first", token);
        await peer.PutAsync("mapped-null", null, token);
        await using var sibling = await cache.SubscribeAsync(8, token);
        await using var first = await cache.SubscribePrimedKeyAsync(key, 8, token);
        await using var second = await cache.SubscribePrimedKeyAsync(key, 8, token);
        await using var missing = await cache.SubscribePrimedKeyAsync("missing", 1, token);
        await using var mapped = await cache.SubscribePrimedKeyAsync("mapped-null", 8, token);
        if (first.Initial != new CacheValue<string?>(true, "first") ||
            second.Initial != first.Initial || missing.Initial != null ||
            mapped.Initial != new CacheValue<string?>(true, null))
        {
            throw new InvalidDataException("Unexpected initial value or presence on a priming key registration.");
        }
        await using var all = sibling.ReadAllAsync(token).GetAsyncEnumerator();
        await using var one = first.ReadAllAsync(token).GetAsyncEnumerator();
        await using var two = second.ReadAllAsync(token).GetAsyncEnumerator();
        await peer.PutAsync("other", "excluded", token);
        await peer.PutAsync(key, "second", token);
        var change = new CacheEvent<string, string?>(CacheEventKind.Updated, key,
            new(true, "first"), new(true, "second"), false, false);
        if (!await all.MoveNextAsync() || all.Current.Key != "other" ||
            !await all.MoveNextAsync() || all.Current != change ||
            !await one.MoveNextAsync() || one.Current != change ||
            !await two.MoveNextAsync() || two.Current != change)
        {
            throw new InvalidDataException("Priming leaked to siblings or lost a full update.");
        }

        await ExpectGapAsync(missing.Completion, "overflow", token);
        await first.DisposeAsync();
        await peer.RemoveAsync(key, token);
        var removal = new CacheEvent<string, string?>(CacheEventKind.Deleted, key,
            new(true, "second"), default, false, false);
        if (!await all.MoveNextAsync() || all.Current != removal ||
            !await two.MoveNextAsync() || two.Current != removal)
        {
            throw new InvalidDataException("Removing a primed key subscriber disturbed a sibling.");
        }
        await peer.PutAsync("mapped-null", "now", token);
        await using var fromNull = mapped.ReadAllAsync(token).GetAsyncEnumerator();
        if (!await fromNull.MoveNextAsync() || fromNull.Current.OldValue != new CacheValue<string?>(true, null)
            || fromNull.Current.NewValue != new CacheValue<string?>(true, "now"))
        {
            throw new InvalidDataException("A change following a primed stored null lost presence.");
        }
        await peer.TruncateAsync(token);
        await ExpectGapAsync(second.Completion, "truncated", token);
        Console.WriteLine("Verified key priming, mapped null, unknown presence, full updates and sibling listeners.");
    }

    private static async Task VerifySelectionAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        string name = $"dist-event-selection-{Guid.NewGuid():N}";
        await using var cache = await observer.GetCacheAsync<string, string?>(name, token);
        await using var peer = await writer.GetCacheAsync<string, string?>(name, token);
        const string key = "selected";
        await peer.PutAsync(key, "before", token);
        await using var selected = await cache.SubscribeAsync(8, token);
        await using var small = await cache.SubscribeAsync(1, token);
        await using var excluded = small.ReadAllAsync(token).ForKey("missing").GetAsyncEnumerator();

        int calls = 0;
        var transitions = selected.ReadAllAsync(token).ForKey(key).SelectTransitions((k, value) =>
        {
            if (k != key)
            {
                throw new InvalidDataException("An excluded key reached the predicate.");
            }
            calls++;
            return value is null or "inside";
        });
        await using var reader = transitions.GetAsyncEnumerator();
        await peer.PutAsync("another", "inside", token);
        await peer.PutAsync(key, null, token);
        await peer.PutAsync(key, "inside", token);
        await peer.PutAsync(key, "outside", token);
        await peer.PutAsync(key, "still outside", token);
        await peer.PutAsync(key, null, token);
        await peer.RemoveAsync(key, token);

        // Filtering is local. Even excluded events can overflow a slow reader.
        await ExpectGapAsync(small.Completion, "overflow", token);
        await ExpectGapAsync(excluded.MoveNextAsync().AsTask(), "overflow", token);
        if (calls != 0)
        {
            throw new InvalidDataException("The predicate ran before enumeration.");
        }

        async Task ExpectAsync(CacheEventTransitionKind kind, CacheValue<string?> before, CacheValue<string?> after)
        {
            var change = new CacheEvent<string, string?>(after.Found ? CacheEventKind.Updated : CacheEventKind.Deleted,
                key, before, after, false, false);
            if (!await reader.MoveNextAsync() || reader.Current.Kind != kind || reader.Current.Change != change)
            {
                throw new InvalidDataException($"Expected {kind} for {change}, received {reader.Current}.");
            }
        }

        // The pre-existing entry produces no priming insert. Keep both sides of each update.
        await ExpectAsync(CacheEventTransitionKind.Entered, new(true, "before"), new(true, null));
        if (calls != 2)
        {
            throw new InvalidDataException("Expected one predicate call per side of the original update.");
        }
        await ExpectAsync(CacheEventTransitionKind.Within, new(true, null), new(true, "inside"));
        await ExpectAsync(CacheEventTransitionKind.Left, new(true, "inside"), new(true, "outside"));
        await ExpectAsync(CacheEventTransitionKind.Entered, new(true, "still outside"), new(true, null));
        await ExpectAsync(CacheEventTransitionKind.Left, new(true, null), default);
        await peer.RemoveAsync("another", token);
        await peer.TruncateAsync(token);
        await ExpectGapAsync(reader.MoveNextAsync().AsTask(), "truncated", token);
        Console.WriteLine("Verified local key selection, filter transitions and listener gaps.");
    }

    private static async Task VerifyNullViewsAsync(ICoherenceSession observer, ICoherenceSession writer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string name = $"dist-watch-null-{Guid.NewGuid():N}";
        await using var cache = await observer.GetCacheAsync<int, long?>(name, token);
        await using var peer = await writer.GetCacheAsync<int, long?>(name, token);
        var value = Extractors.Identity<long?>();
        await peer.PutAsync(1, null, token);
        await using var nulls = cache.WatchQueryAsync(value.EqualTo(null), 1,
            cancellationToken: token).GetAsyncEnumerator();
        await using var nonNulls = cache.WatchQueryAsync(value.NotEqualTo(null), 1,
            cancellationToken: token).GetAsyncEnumerator();
        if (!await nulls.MoveNextAsync() || nulls.Current.Single() is not { Key: 1, Value: null } ||
            !await nonNulls.MoveNextAsync() || nonNulls.Current.Count != 0)
        {
            throw new InvalidDataException("A mapped null appeared in the wrong initial view.");
        }
        await peer.PutAsync(1, 0L, token);
        if (!await nulls.MoveNextAsync() || nulls.Current.Count != 0 ||
            !await nonNulls.MoveNextAsync() || nonNulls.Current.Single() is not { Key: 1, Value: 0L })
        {
            throw new InvalidDataException("Replacing a mapped null with zero did not update both views.");
        }
        await peer.ClearAsync(token);
        Console.WriteLine("Verified IS NULL and IS NOT NULL views across a null-to-zero update.");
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
