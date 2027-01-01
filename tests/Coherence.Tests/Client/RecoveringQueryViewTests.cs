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
public class RecoveringQueryViewTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static string Name => $"dist-view-recovery-{Guid.NewGuid():N}";

    [TestCase(false)]
    [TestCase(true)]
    public async Task LateOrderingCannotPublishAcrossAnOverflowOrDisconnect(bool disconnect)
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        await cache.PutAsync(2, 2);
        using var pause = new PausedComparison();
        await using var view = await cache.OpenRecoveringQueryAsync(
            Filters.Always<int>(), 2, maxRecoveries: 1, comparison: pause.Compare, eventCapacity: 1);
        await using var witness = await cache.SubscribeAsync();
        await using var events = witness.ReadAllAsync().GetAsyncEnumerator();
        var initial = await view.GetSnapshotAsync();
        Assert.AreEqual(1, initial[0].Value);
        Assert.IsTrue(view.IsReady);

        pause.Arm();
        await cache.PutAsync(1, 3);
        Task<IReadOnlyList<KeyValuePair<int, int>>> waiting;
        try
        {
            await pause.Entered.WaitAsync(Limit);
            Assert.IsFalse(view.IsReady);
            if (disconnect)
            {
                link.Disconnect();
                await Check.ThatAsync(() => witness.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
                using var independent = Tangosol.Net.CacheFactory.GetCache(cache.Name);
                independent[1] = 5;
            }
            else
            {
                // Two changes during ordering overrun this view's one-slot queue.
                await cache.PutAsync(1, 4);
                await cache.PutAsync(1, 5);
                for (int value = 3; value <= 5; value++)
                {
                    Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
                    Assert.AreEqual(value, events.Current.NewValue.Value);
                }
                Assert.IsFalse(witness.Completion.IsCompleted);
            }

            waiting = view.GetSnapshotAsync();
            Assert.IsFalse(waiting.IsCompleted);
            using var caller = new CancellationTokenSource();
            var cancelled = view.GetSnapshotAsync(caller.Token);
            caller.Cancel();
            await Check.ThatAsync(() => cancelled.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
            Assert.IsFalse(waiting.IsCompleted);
        }
        finally
        {
            pause.Resume();
        }

        var rebuilt = await waiting.WaitAsync(Limit);
        Assert.AreEqual(2, rebuilt[0].Value);
        Assert.AreEqual(5, rebuilt[1].Value);
        Assert.AreEqual(1, initial[0].Value);
        Assert.AreEqual(1, view.RecoveryCount);
        Assert.AreEqual(disconnect ? 2 : 1, link.Connections);
        Assert.IsTrue(view.IsReady);
        if (disconnect)
        {
            // The lifetime budget is exhausted. No automatic second reconnect.
            link.Disconnect();
            await Check.ThatAsync(() => view.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
            await Check.ThatAsync(() => view.GetSnapshotAsync().WaitAsync(Limit), Throws.TypeOf<IOException>());
            Assert.IsFalse(view.IsReady);
            Assert.AreEqual(2, link.Connections);
        }
        else
        {
            await view.DisposeAsync();
            await cache.PutAsync(1, 6);
            Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
            Assert.AreEqual(6, events.Current.NewValue.Value);
        }
        await cache.ClearAsync();
    }

    [Test]
    public async Task DisconnectDuringInitialQueryRequiresANewRegistrationAndCompleteResult()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        // An acknowledged peer subscription makes the next request the query itself.
        await using var witness = await cache.SubscribeAsync();
        var held = link.HoldReply();
        var opening = cache.OpenRecoveringQueryAsync(Filters.Always<int>(), 1, maxRecoveries: 1);
        try
        {
            await held.WaitAsync(Limit);
            using var independent = Tangosol.Net.CacheFactory.GetCache(cache.Name);
            independent[1] = 2;
            link.Disconnect();
        }
        finally
        {
            link.Resume();
        }
        await using var view = await opening.WaitAsync(Limit);
        Assert.AreEqual(1, view.RecoveryCount);
        Assert.AreEqual(2, (await view.GetSnapshotAsync())[0].Value);
        Assert.AreEqual(2, link.Connections);
        await Check.ThatAsync(() => witness.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
        await cache.ClearAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LimitsAndComparisonFailuresAreTerminal(bool compare)
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        await Check.ThatAsync(() => cache.OpenRecoveringQueryAsync(Filters.Always<int>(), 2, 0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        await using var view = await cache.OpenRecoveringQueryAsync(Filters.Always<int>(), compare ? 2 : 1, 1,
            (_, _) => throw new IOException("comparison"));
        await cache.PutAsync(2, 2);
        await Check.ThatAsync(() => view.Completion.WaitAsync(Limit), Throws.TypeOf<InvalidOperationException>());
        Assert.IsFalse(view.IsReady);
        Assert.AreEqual(0, view.RecoveryCount);
        await Check.ThatAsync(() => view.GetSnapshotAsync().WaitAsync(Limit), Throws.TypeOf<InvalidOperationException>());
        await cache.ClearAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalClosureStopsTheObserverWithoutReacquiringTheCache(bool closeSession)
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await using var view = await cache.OpenRecoveringQueryAsync(Filters.Always<int>(), 1, 1);
        Assert.IsTrue(view.IsReady);
        if (closeSession)
        {
            await session.DisposeAsync().AsTask().WaitAsync(Limit);
        }
        else
        {
            await cache.ReleaseAsync().WaitAsync(Limit);
        }
        await view.Completion.WaitAsync(Limit);
        Assert.IsFalse(view.IsReady);
        Assert.AreEqual(0, view.RecoveryCount);
        Assert.AreEqual(1, link.Connections);
        await Check.ThatAsync(() => view.GetSnapshotAsync().WaitAsync(Limit), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public async Task LostLastRemovalIsReportedOnDisposalWithoutReconnect()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        var view = await cache.OpenRecoveringQueryAsync(Filters.Always<int>(), 1, 1);
        var held = link.HoldReply();
        var removal = view.DisposeAsync().AsTask();
        try
        {
            await held.WaitAsync(Limit);
            Assert.IsFalse(view.IsReady);
            Assert.IsFalse(removal.IsCompleted);
            link.Disconnect();
            await removal.WaitAsync(Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Assert.IsTrue(removal.IsFaulted);
            Assert.AreSame(view.Completion.Exception.InnerException, removal.Exception.InnerException);
            Assert.AreEqual(1, link.Connections);
        }
        finally
        {
            link.Resume();
        }
    }

    [Test]
    public async Task DisposalStopsWaitersAndNeverPublishesAnInFlightRefresh()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(Name);
        await cache.PutAsync(1, 1);
        using var pause = new PausedComparison();
        await using var view = await cache.OpenRecoveringQueryAsync(Filters.Always<int>(), 2, 1, pause.Compare);
        pause.Arm();
        await cache.PutAsync(2, 2);
        Task disposing;
        try
        {
            await pause.Entered.WaitAsync(Limit);
            var waiting = view.GetSnapshotAsync();
            disposing = view.DisposeAsync().AsTask();
            await Check.ThatAsync(() => waiting.WaitAsync(Limit), Throws.TypeOf<ObjectDisposedException>());
            Assert.IsFalse(view.IsReady);
        }
        finally
        {
            pause.Resume();
        }
        await disposing.WaitAsync(Limit);
        await view.Completion.WaitAsync(Limit);
        Assert.IsFalse(view.IsReady);
        Assert.AreEqual(2, (await cache.GetAsync(2)).Value);
        await cache.ClearAsync();
    }

    private sealed class PausedComparison : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _resume = new();
        private int _pause;

        internal Task Entered => _entered.Task;
        internal void Arm() => Volatile.Write(ref _pause, 1);
        internal void Resume() => _resume.Set();

        internal int Compare(KeyValuePair<int, int> left, KeyValuePair<int, int> right)
        {
            if (Interlocked.Exchange(ref _pause, 0) == 1)
            {
                _entered.TrySetResult();
                if (!_resume.Wait(Limit))
                {
                    throw new TimeoutException("Concurrent test operation did not finish.");
                }
            }
            return left.Value.CompareTo(right.Value);
        }

        public void Dispose() => _resume.Dispose();
    }
}
