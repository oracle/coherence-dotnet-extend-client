/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Client.Views;
using Check = NUnit.Framework.Assert;
using TestLink = Tangosol.Client.ConnectionFaultTests.TestLink;

namespace Tangosol.Client;

[TestFixture]
public class QueryViewTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static string Name => $"dist-watch-{Guid.NewGuid():N}";

    [Test]
    public async Task InvalidationDuringInitialOrderingDiscardsTheOldResult()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        await cache.PutAsync(2, 2);
        await using var witness = await cache.SubscribeAsync();
        await using var events = witness.ReadAllAsync().GetAsyncEnumerator();
        var sorting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        int Compare(KeyValuePair<int, int> a, KeyValuePair<int, int> b)
        {
            sorting.TrySetResult();
            if (!resume.Wait(Limit))
            {
                throw new TimeoutException("Timed out waiting for the concurrent update.");
            }
            return a.Value.CompareTo(b.Value);
        }

        await using var view = cache.WatchQueryAsync(Filters.Always<int>(), 2, Compare).GetAsyncEnumerator();
        var initial = Task.Run(async () => await view.MoveNextAsync());
        try
        {
            await sorting.Task.WaitAsync(Limit);
            await cache.PutAsync(1, 3);
            Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
            Assert.AreEqual(3, events.Current.NewValue.Value);
        }
        finally
        {
            resume.Set();
        }
        Assert.IsTrue(await initial.WaitAsync(Limit));
        Assert.AreEqual(2, view.Current[0].Key);
        Assert.AreEqual(3, view.Current[1].Value);
        await cache.ClearAsync();
    }

    [Test]
    public async Task OverflowEndsTheEnumerationAndANewEnumerationRebuildsFromStorage()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, string>(Name);
        await using var witness = await cache.SubscribeAsync();
        await using var events = witness.ReadAllAsync().GetAsyncEnumerator();
        var query = cache.WatchQueryAsync(Filters.Always<string>(), 2, eventCapacity: 1);
        await using var view = query.GetAsyncEnumerator();
        Assert.IsTrue(await view.MoveNextAsync());
        Assert.IsEmpty(view.Current);
        await cache.PutAsync(1, "one");
        await cache.PutAsync(1, null);
        for (int i = 0; i < 2; i++)
        {
            Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        }
        await Check.ThatAsync(() => view.MoveNextAsync().AsTask().WaitAsync(Limit), Throws.TypeOf<IOException>());
        await using var recovered = query.GetAsyncEnumerator();
        Assert.IsTrue(await recovered.MoveNextAsync());
        Assert.AreEqual(1, recovered.Current.Count);
        Assert.IsNull(recovered.Current[0].Value);
        await cache.RemoveAsync(1);
    }

    [Test]
    public async Task LostRegistrationStopsAPendingRefreshUntilExplicitRebuild()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        var query = cache.WatchQueryAsync(Filters.Always<int>(), 2);
        await using var view = query.GetAsyncEnumerator();
        Assert.IsTrue(await view.MoveNextAsync());
        var next = view.MoveNextAsync().AsTask();
        link.Disconnect();
        await Check.ThatAsync(() => next.WaitAsync(Limit), Throws.TypeOf<IOException>());
        Assert.AreEqual(1, link.Connections);
        await cache.PutAsync(1, 2);
        await using var replacement = query.GetAsyncEnumerator();
        Assert.IsTrue(await replacement.MoveNextAsync());
        Assert.AreEqual(2, replacement.Current[0].Value);
        Assert.AreEqual(2, link.Connections);
        await cache.ClearAsync();
    }

    [Test]
    public async Task ResultOverflowAndCallerCancellationLeaveTheCacheUsable()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        await cache.PutAsync(2, 2);
        await using var small = cache.WatchQueryAsync(Filters.Always<int>(), 1).GetAsyncEnumerator();
        await Check.ThatAsync(() => small.MoveNextAsync().AsTask(), Throws.TypeOf<InvalidOperationException>());

        using var caller = new CancellationTokenSource();
        await using var view = cache.WatchQueryAsync(Filters.Always<int>(), 2).GetAsyncEnumerator(caller.Token);
        Assert.IsTrue(await view.MoveNextAsync());
        var next = view.MoveNextAsync().AsTask();
        caller.Cancel();
        await Check.ThatAsync(() => next.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
        Assert.AreEqual(2, (await cache.GetAsync(2)).Value);
        await cache.ClearAsync();
    }
}
