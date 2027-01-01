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
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Views;
using Check = NUnit.Framework.Assert;
using TestLink = Tangosol.Client.ConnectionFaultTests.TestLink;

namespace Tangosol.Client;

[TestFixture]
public class NearCacheTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static string Name => $"dist-near-{Guid.NewGuid():N}";

    [Test]
    public async Task MissingMappingsAreFetchedAgainAndAPendingReadCanBeCancelled()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var remote = await session.GetCacheAsync<string, int>(Name);
        await using var near = await remote.OpenNearCacheAsync(1);
        Assert.IsFalse((await near.GetAsync("absent")).Found);
        using var caller = new CancellationTokenSource();
        var held = link.HoldReply();
        var miss = near.GetAsync("absent", caller.Token);
        try
        {
            await held.WaitAsync(Limit);
            caller.Cancel();
            await Check.ThatAsync(() => miss.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            link.Resume();
        }
        await remote.PutAsync("absent", 0);
        Assert.AreEqual(new CacheValue<int>(true, 0), await near.GetAsync("absent"));
        await remote.RemoveAsync("absent");
    }

    [Test]
    public async Task InvalidationDuringAMissPreventsTheLateFill()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var remote = await session.GetCacheAsync<string, byte[]>(Name);
        await remote.PutAsync("a", [1, 2, 3]);
        await using var near = await remote.OpenNearCacheAsync(1);
        var held = link.HoldReply();
        var first = near.GetAsync("a");
        try
        {
            await held.WaitAsync(Limit);
            Assert.IsFalse(first.IsCompleted);
            near.Invalidate("a");
        }
        finally
        {
            link.Resume();
        }
        var previous = (await first.WaitAsync(Limit)).Value;
        var fresh = (await near.GetAsync("a")).Value;
        Assert.AreEqual(new byte[] { 1, 2, 3 }, previous);
        Assert.AreEqual(previous, fresh);
        Assert.AreNotSame(previous, fresh);
        Assert.AreSame(fresh, (await near.GetAsync("a")).Value);
        await remote.RemoveAsync("a");
    }

    [Test]
    public async Task CapacityAppliesToLeastRecentlyUsedEntriesAndCancellationAppliesToHits()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var remote = await session.GetCacheAsync<string, byte[]>(Name);
        await Check.ThatAsync(() => remote.OpenNearCacheAsync(0), Throws.TypeOf<ArgumentOutOfRangeException>());
        foreach (string key in new[] { "a", "b", "c" })
        {
            await remote.PutAsync(key, [42]);
        }
        await using var near = await remote.OpenNearCacheAsync(2);
        var a = (await near.GetAsync("a")).Value;
        var b = (await near.GetAsync("b")).Value;
        Assert.AreSame(a, (await near.GetAsync("a")).Value);
        await near.GetAsync("c");
        Assert.AreSame(a, (await near.GetAsync("a")).Value);
        await Check.ThatAsync(() => near.GetAsync("a", new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.AreNotSame(b, (await near.GetAsync("b")).Value);
        await near.DisposeAsync();
        await Check.ThatAsync(() => near.GetAsync("a"), Throws.TypeOf<ObjectDisposedException>());
        Assert.IsFalse(remote.IsReleased);
        await remote.ClearAsync();
    }

    [Test]
    public async Task ConnectionLossRetiresHitsAndReopeningUsesAFreshListener()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var remote = await session.GetCacheAsync<string, int>(Name);
        await remote.PutAsync("a", 1);
        await using var near = await remote.OpenNearCacheAsync(1);
        Assert.AreEqual(1, (await near.GetAsync("a")).Value);
        link.Disconnect();
        await Check.ThatAsync(() => near.Completion.WaitAsync(Limit), Throws.InstanceOf<IOException>());
        await Check.ThatAsync(() => near.GetAsync("a"), Throws.InstanceOf<IOException>());
        Assert.AreEqual(1, link.Connections);
        await remote.PutAsync("a", 2);
        await using var fresh = await remote.OpenNearCacheAsync(1);
        await near.DisposeAsync();
        Assert.AreEqual(2, (await fresh.GetAsync("a")).Value);
        await remote.RemoveAsync("a");
        await remote.ReleaseAsync();
        await fresh.Completion.WaitAsync(Limit);
        await Check.ThatAsync(() => fresh.GetAsync("a"), Throws.TypeOf<ObjectDisposedException>());
    }
}
