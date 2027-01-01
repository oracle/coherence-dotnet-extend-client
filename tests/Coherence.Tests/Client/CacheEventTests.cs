/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using ClientChecks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Extend;
using Check = NUnit.Framework.Assert;
using TestLink = Tangosol.Client.ConnectionFaultTests.TestLink;

namespace Tangosol.Client;

[TestFixture]
public class CacheEventTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static string Name => $"dist-event-{Guid.NewGuid():N}";

    [Test]
    public async Task FullEventsBetweenSeparateSessions()
    {
        await using var reader = new TestLink("10s");
        await using var writer = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(reader.Config).ConnectAsync();
        await using var peer = await Coherence.CreateBuilder().UseExtend(writer.Config).ConnectAsync();
        await CacheEventChecks.VerifyAsync(session, peer);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RegistrationWaitsForAckEvenWhenCallerStopsWaiting(bool cancel)
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        using var caller = new CancellationTokenSource();
        var held = link.HoldReply();
        var opening = cache.SubscribeAsync(cancellationToken: caller.Token);
        try
        {
            await held.WaitAsync(Limit);
            Assert.IsFalse(opening.IsCompleted);
            if (cancel)
            {
                caller.Cancel();
                await Check.ThatAsync(() => opening.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
            }
        }
        finally
        {
            link.Resume();
        }

        await using var subscription = await (cancel ? cache.SubscribeAsync() : opening).WaitAsync(Limit);
        await using var events = subscription.ReadAllAsync().GetAsyncEnumerator();
        await cache.PutAsync("key", 0);
        Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual(new CacheValue<int>(true, 0), events.Current.NewValue);
        Assert.IsFalse(events.Current.OldValue.Found);
        await cache.RemoveAsync("key");
    }

    [Test]
    public async Task ConcurrentDisposalsShareTheLastRemovalBarrier()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        var first = await cache.SubscribeAsync();
        var second = await cache.SubscribeAsync();
        var held = link.HoldReply();
        await first.DisposeAsync().AsTask().WaitAsync(Limit);
        var removal = second.DisposeAsync().AsTask();
        var duplicate = second.DisposeAsync().AsTask();
        try
        {
            await held.WaitAsync(Limit);
            Assert.IsFalse(removal.IsCompleted);
            Assert.IsFalse(duplicate.IsCompleted);
            Assert.IsTrue(second.Completion.IsCompletedSuccessfully);
        }
        finally
        {
            link.Resume();
        }
        await Task.WhenAll(removal, duplicate).WaitAsync(Limit);
        await using var replacement = await cache.SubscribeAsync();
        await using var events = replacement.ReadAllAsync().GetAsyncEnumerator();
        await cache.PutAsync("key", 1);
        Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual("key", events.Current.Key);
        await cache.RemoveAsync("key");
    }

    [Test]
    public async Task DisconnectTerminatesOldReaderAndRequiresExplicitSubscription()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        await using var stale = await cache.SubscribeAsync();
        await using var events = stale.ReadAllAsync().GetAsyncEnumerator();
        var reading = events.MoveNextAsync().AsTask();
        link.Disconnect();
        await Check.ThatAsync(() => reading.WaitAsync(Limit), Throws.TypeOf<IOException>());
        Assert.AreEqual(1, link.Connections);

        await using var live = await cache.SubscribeAsync().WaitAsync(Limit);
        await stale.DisposeAsync();
        await using var fresh = live.ReadAllAsync().GetAsyncEnumerator();
        await cache.PutAsync("key", 2);
        Assert.IsTrue(await fresh.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual(new CacheValue<int>(true, 2), fresh.Current.NewValue);
        Assert.AreEqual(2, link.Connections);
        await cache.RemoveAsync("key");
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task LosingARegistrationOrRemovalReplyNeverReplaysTheRequest(bool add, bool closeSession)
    {
        await using var link = new TestLink("60s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        var active = add ? null : await cache.SubscribeAsync();
        var held = link.HoldReply();
        Task change = add ? cache.SubscribeAsync() : active.DisposeAsync().AsTask();
        try
        {
            await held.WaitAsync(Limit);
            if (closeSession)
            {
                await session.DisposeAsync().AsTask().WaitAsync(Limit);
            }
            else
            {
                link.Disconnect();
            }
            await change.WaitAsync(Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Assert.IsTrue(change.IsFaulted || change.IsCanceled);
            Assert.AreEqual(1, link.Connections);
        }
        finally
        {
            link.Resume();
        }
        if (!closeSession)
        {
            await using var replacement = await cache.SubscribeAsync().WaitAsync(Limit);
            Assert.AreEqual(2, link.Connections);
        }
    }

    [Test]
    public async Task NullForANonNullableValueFailsTheReaderWithoutBreakingTheConnection()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        using var peer = Tangosol.Net.CacheFactory.GetCache(cache.Name);
        await using var subscription = await cache.SubscribeAsync();
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        peer["key"] = null;
        await Check.ThatAsync(() => reader.MoveNextAsync().AsTask().WaitAsync(Limit), Throws.TypeOf<InvalidCastException>());
        await Check.ThatAsync(() => subscription.Completion, Throws.TypeOf<InvalidCastException>());
        peer.Remove("key");
        await cache.PutAsync("key", 42);
        Assert.AreEqual(42, (await cache.GetAsync("key")).Value);
        Assert.AreEqual(1, link.Connections);
        await cache.RemoveAsync("key");
    }

    [Test]
    public async Task CancellingAReadLeavesSubscriptionUsableUntilSessionCloses()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.SubscribeAsync(0));
        await using var subscription = await cache.SubscribeAsync();
        using var caller = new CancellationTokenSource();
        await using var reader = subscription.ReadAllAsync(caller.Token).GetAsyncEnumerator();
        var reading = reader.MoveNextAsync().AsTask();
        await using var other = subscription.ReadAllAsync().GetAsyncEnumerator();
        await Check.ThatAsync(() => other.MoveNextAsync().AsTask(), Throws.TypeOf<InvalidOperationException>());
        caller.Cancel();
        await Check.ThatAsync(() => reading.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());

        await cache.PutAsync("key", 3);
        await using var fresh = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await fresh.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual(new CacheValue<int>(true, 3), fresh.Current.NewValue);
        await cache.RemoveAsync("key");
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.IsFalse(await fresh.MoveNextAsync());
        Assert.Throws<ObjectDisposedException>(() => cache.SubscribeAsync());
    }
}
