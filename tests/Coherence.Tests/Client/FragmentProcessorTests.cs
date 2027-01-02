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
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

[TestFixture]
public class FragmentProcessorTests
{
    [Test]
    public void RejectsInvalidSelectionsBeforeDispatch()
    {
        var city = Extractors.Property<Address, string>("city");
        var state = Extractors.Property<Address, string?>("state");
        Assert.Throws<ArgumentNullException>(() => Processors.Fragment<Address, string, string?>(null!, state));
        Assert.Throws<ArgumentNullException>(() => Processors.Fragment<Address, string, string?>(city, null!));
        Assert.Throws<ArgumentException>(() => Processors.Fragment(city, city));
        Assert.Throws<ArgumentException>(() => Processors.Fragment(Extractors.Identity<Address>(), state));
        Assert.Throws<ArgumentException>(() => Processors.Fragment(city, Extractors.Identity<Address>()));
        Assert.Throws<NotSupportedException>(() =>
            Processors.Fragment(city, Extractors.Property<Address, Address>("other")));
        Assert.Throws<NotSupportedException>(() =>
            Processors.Fragment(city, Extractors.Property<Address, DayOfWeek>("other")));
    }

    [Test]
    public async Task ProjectsInRequestOrderOrRejectsTheLegacyProtocolBeforeSending()
    {
        string name = $"dist-typed-fragment-{Guid.NewGuid():N}";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        int version = ((RemoteNamedCache)classic.NamedCache).Channel.MessageFactory.Version;
        TestContext.WriteLine($"NamedCache protocol v{version}");
        using var requests = new MemoryStream();
        await using var link = new ConnectionFaultTests.TestLink("15s", requests);
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        await using var cache = await session.GetCacheAsync<OrderKey, Address>(name);
        var key = new OrderKey(123);
        var missing = new OrderKey(456);
        var city = Extractors.Property<Address, string>("city");
        var state = Extractors.Property<Address, string?>("state");
        var projection = Processors.Fragment(state, city);
        try
        {
            await cache.PutAsync(key, new Address("Main", "Boston", null, "02110"));
            await Check.ThatAsync(() => cache.InvokeAsync(key, projection, new CancellationToken(true)),
                Throws.InstanceOf<OperationCanceledException>());
            if (version < 11)
            {
                long before = CapturedBytes(requests);
                Assert.Greater(before, 0);
                await Check.ThatAsync(() => cache.InvokeAsync(key, projection),
                    Throws.InstanceOf<NotSupportedException>().With.Message.Contains($"v{version}"));
                await Check.ThatAsync(() => cache.InvokeAllAsync([key], projection),
                    Throws.InstanceOf<NotSupportedException>().With.Message.Contains($"v{version}"));
                Assert.AreEqual(before, CapturedBytes(requests), "The legacy proxy received a fragment request.");
                Assert.AreEqual(false, cache.IsDestroyed);
            }
            else
            {
                var result = await cache.InvokeAsync(key, projection);
                Assert.IsTrue(result.Found);
                Assert.IsNull(result.Value.First);
                Assert.AreEqual("Boston", result.Value.Second);
                Assert.IsFalse((await cache.InvokeAsync(missing, projection)).Found);
                var batch = await cache.InvokeAllAsync([missing, key, new OrderKey(123)], projection);
                Assert.AreEqual(1, batch.Count);
                Assert.AreEqual(result.Value, batch[key]);
                var wrong = Processors.Fragment(state, Extractors.Property<Address, int>("city"));
                await Check.ThatAsync(() => cache.InvokeAsync(key, wrong), Throws.TypeOf<InvalidCastException>());
                await Check.ThatAsync(() => cache.InvokeAllAsync([key], wrong), Throws.TypeOf<InvalidCastException>());
            }
            Assert.AreEqual("Boston", (await cache.InvokeAsync(key, Processors.Extract(city))).Value);
            Assert.AreEqual("Main", (await cache.GetAsync(key)).Value!.Street);
            Assert.IsFalse((await cache.GetAsync(missing)).Found);
            Assert.AreEqual(1, link.Connections, "The fragment request forced a reconnect.");
        }
        finally
        {
            await cache.RemoveAsync(key);
        }
    }

    private static long CapturedBytes(MemoryStream requests)
    {
        lock (requests)
        {
            return requests.Length;
        }
    }
}
