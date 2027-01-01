/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Verify processor behavior with real Extend sessions.</summary>
[TestFixture]
public class CacheProcessorTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";

    [Test]
    public async Task ProcessorsRunOncePerPresentEntry()
    {
        await using var first = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var second = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await ProcessorChecks.VerifyAsync(first, second);
    }

    [Test]
    public async Task ProcessorBatchesReturnCompleteResultsOrReportUncertainty()
    {
        await using var first = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var second = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await ProcessorChecks.VerifyBatchAsync(first, second);
    }

    [Test]
    public async Task ExtractorProcessorUsesServerPropertiesAndAssociatedKeys()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<OrderKey, Address>($"dist-processor-{Guid.NewGuid():N}");
        var key = new OrderKey(5488);
        var city = Processors.Extract(Extractors.Property<Address, string>("city"));
        try
        {
            await cache.PutAsync(key, new Address { City = "Boston" });
            Assert.AreEqual(new CacheValue<string>(true, "Boston"), await cache.InvokeAsync(key, city));
            var batch = await cache.InvokeAllAsync([key, new OrderKey(5488), new OrderKey(5489)], city);
            Assert.AreEqual(1, batch.Count);
            Assert.AreEqual("Boston", batch[key]);
            var wrong = Processors.Extract(Extractors.Property<Address, long>("city"));
            await Check.ThatAsync(() => cache.InvokeAsync(key, wrong), Throws.TypeOf<InvalidCastException>());
            await Check.ThatAsync(() => cache.InvokeAllAsync([key], wrong), Throws.TypeOf<InvalidCastException>());
            Assert.AreEqual("Boston", (await cache.GetAsync(key)).Value.City);
        }
        finally
        {
            await cache.RemoveAsync(key);
        }
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task LateCancellationDistinguishesReadFromMutation(bool mutate, bool batch)
    {
        var limit = TimeSpan.FromSeconds(15);
        await using var link = new ConnectionFaultTests.TestLink("15s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var name = $"dist-processor-{Guid.NewGuid():N}";
        var cache = await session.GetCacheAsync<string, long>(name);
        await using var peer = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var observer = await peer.GetCacheAsync<string, long>(name);
        using var caller = new CancellationTokenSource();
        await observer.PutAsync("key", 39L);
        try
        {
            var reply = link.HoldReply();
            var op = mutate ? Processors.Increment(3) : Processors.Extract(Extractors.Identity<long>());
            Task pending = batch
                ? cache.InvokeAllAsync(["key", "absent"], op, caller.Token)
                : cache.InvokeAsync("key", op, caller.Token);
            await reply.WaitAsync(limit);
            Assert.AreEqual(mutate ? 42L : 39L, (await observer.GetAsync("key")).Value);
            caller.Cancel();
            if (mutate)
            {
                await Check.ThatAsync(() => pending.WaitAsync(limit), Throws.TypeOf<UncertainMutationException>());
            }
            else
            {
                await Check.ThatAsync(() => pending.WaitAsync(limit), Throws.InstanceOf<OperationCanceledException>());
            }
            await observer.PutAsync("key", 99L);
            link.Resume();
            Assert.AreEqual(new CacheValue<long>(true, 99L), await cache.GetAsync("key"));
        }
        finally
        {
            link.Resume();
            await observer.RemoveAsync("key");
        }
    }

    [Test]
    public async Task InvalidOrCancelledInvocationDoesNotWrite()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var name = $"dist-processor-{Guid.NewGuid():N}";
        var cache = await session.GetCacheAsync<string, long>(name);
        var add = Processors.Increment(9);
        await cache.PutAsync("key", 1L);
        try
        {
            Check.Throws<ArgumentNullException>(() => { _ = cache.InvokeAsync(null, add); });
            Check.Throws<OperationCanceledException>(() =>
            {
                _ = cache.InvokeAsync("key", add, new CancellationToken(true));
            });
            Check.Throws<ArgumentNullException>(() => { _ = cache.InvokeAllAsync(["key", null], add); });
            Check.Throws<OperationCanceledException>(() =>
            {
                _ = cache.InvokeAllAsync(["key"], add, new CancellationToken(true));
            });
            await cache.ReleaseAsync();
            Check.Throws<ObjectDisposedException>(() => { _ = cache.InvokeAllAsync([], add); });
            Check.Throws<ObjectDisposedException>(() => { _ = cache.InvokeAsync("key", add); });
            var reopened = await session.GetCacheAsync<string, long>(name);
            var read = Processors.Extract(Extractors.Identity<long>());
            Assert.AreEqual(new CacheValue<long>(true, 1L), await reopened.InvokeAsync("key", read));
        }
        finally
        {
            var current = await session.GetCacheAsync<string, long>(name);
            await current.RemoveAsync("key");
        }
    }
}
