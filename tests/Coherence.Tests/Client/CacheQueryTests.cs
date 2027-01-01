/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Net;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Verify bounded typed queries on all supported Extend proxies.</summary>
[TestFixture]
public class CacheQueryTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";
    private static string CacheName => $"dist-typed-query-{Guid.NewGuid():N}";

    [Test]
    public async Task FilteredQueriesAndAggregationsReuseDefinitionsAcrossCalls()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long?>(CacheName);
        var value = Extractors.Identity<long?>();
        var range = value.AtLeast(12L).And(value.LessThan(19L));
        var sum = Aggregations.LongSum();
        var count = Aggregations.Count();
        try
        {
            Assert.AreEqual(0, await cache.AggregateAsync(count));
            Assert.IsNull(await cache.AggregateAsync(sum));
            Assert.IsEmpty(await cache.QueryAsync(range, 8));
            await cache.PutAllAsync(Enumerable.Range(1, 47).ToDictionary(i => i, i => (long?)i));
            await cache.PutAsync(0, null);
            Assert.AreEqual(48, await cache.AggregateAsync(count));
            Assert.AreEqual(7, await cache.AggregateAsync(count, range));
            Assert.AreEqual(105L, await cache.AggregateAsync(sum, range));
            Assert.AreEqual(1, await cache.AggregateAsync(count, value.EqualTo(null)));
            Assert.IsNull((await cache.QueryAsync(value.EqualTo(null), 1)).Single().Value);

            var ordered = await cache.QueryOrderedAsync(range, 7, (x, y) => y.Key.CompareTo(x.Key));
            Assert.AreEqual(Enumerable.Range(12, 7).Reverse().ToArray(), ordered.Select(row => row.Key).ToArray());
            Assert.IsTrue(ordered.All(row => row.Key == row.Value));
            await Check.ThatAsync(() => cache.QueryAsync(range, 6), Throws.InvalidOperationException);
            await Check.ThatAsync(() => cache.QueryOrderedAsync(range, 6, (_, _) => throw new Exception()),
                Throws.InvalidOperationException);
            var alternative = value.AtMost(1).Or(value.GreaterThan(46));
            Assert.AreEqual(2, await cache.AggregateAsync(count, alternative));
            Assert.AreEqual(46, await cache.AggregateAsync(count, alternative.Not()));
            Assert.AreEqual(47, await cache.AggregateAsync(count, value.NotEqualTo(null)));

            await cache.PutAsync(12, 99L);
            Assert.AreEqual(6, (await cache.QueryAsync(range, 6)).Count);
            Assert.AreEqual(93L, await cache.AggregateAsync(sum, range));
        }
        finally
        {
            await cache.ClearAsync();
        }
    }

    [Test]
    public async Task IndependentScansUseBoundedPagesAndRespectCancellation()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, int>(CacheName);
        await using (var empty = cache.ScanPagesAsync(7).GetAsyncEnumerator())
        {
            Assert.IsFalse(await empty.MoveNextAsync());
        }
        await cache.PutAllAsync(Enumerable.Range(1, 37).ToDictionary(i => i, i => i));
        async Task Scan()
        {
            var sizes = new List<int>();
            var keys = new List<int>();
            await foreach (var page in cache.ScanPagesAsync(7))
            {
                sizes.Add(page.Count);
                keys.AddRange(page.Select(row => row.Key));
                Assert.IsTrue(page.All(row => row.Key == row.Value));
            }
            Assert.AreEqual(new[] { 7, 7, 7, 7, 7, 2 }, sizes.ToArray());
            Assert.AreEqual(Enumerable.Range(1, 37).ToArray(), keys.Order().ToArray());
        }
        try
        {
            await Task.WhenAll(Scan(), Scan());
            using var cancel = new CancellationTokenSource();
            await using var partial = cache.ScanPagesAsync(4).GetAsyncEnumerator(cancel.Token);
            Assert.IsTrue(await partial.MoveNextAsync());
            cancel.Cancel();
            await Check.ThatAsync(() => partial.MoveNextAsync().AsTask(), Throws.InstanceOf<OperationCanceledException>());
            await using var tooSmall = cache.ScanPagesAsync(4, maxTransferRows: 1).GetAsyncEnumerator();
            await Check.ThatAsync(() => tooSmall.MoveNextAsync().AsTask(), Throws.TypeOf<InvalidDataException>());
            await using var stale = cache.ScanPagesAsync(4).GetAsyncEnumerator();
            Assert.IsTrue(await stale.MoveNextAsync());
            await cache.ReleaseAsync();
            await Check.ThatAsync(() => stale.MoveNextAsync().AsTask(), Throws.TypeOf<ObjectDisposedException>());
        }
        finally
        {
            await (await session.GetCacheAsync<int, int>(cache.Name)).ClearAsync();
        }
    }

    [Test]
    public async Task PartitionCookiesSpanMultipleWireTransfers()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await QueryScan.VerifyAsync(session);
    }

    [Test]
    public async Task PropertyIndexesWorkWithPortableModelsAndAssociatedKeys()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<OrderKey, Address>(CacheName);
        var city = Extractors.Property<Address, string>("city");
        var filter = city.EqualTo("Boston");
        var key = new OrderKey(54321);
        await cache.AddIndexAsync(city, ordered: true);
        try
        {
            await cache.PutAsync(key, new Address { City = "Boston" });
            await cache.PutAsync(new OrderKey(54322), new Address { City = "London" });
            var match = (await cache.QueryAsync(filter, 1)).Single();
            Assert.AreEqual("Boston", match.Value.City);
            Assert.AreEqual("Boston", (await cache.GetAsync(match.Key)).Value.City);
            Assert.AreEqual(1, await cache.AggregateAsync(Aggregations.Count(), filter));
            await cache.PutAsync(key, new Address { City = "New York" });
            Assert.IsEmpty(await cache.QueryAsync(filter, 1));
        }
        finally
        {
            await cache.RemoveIndexAsync(city);
            await cache.ClearAsync();
        }
    }

    [Test]
    public async Task InvalidArgumentsCancellationAndReleaseDoNotDispatch()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, string>(CacheName);
        var filter = Filters.Always<string>();
        var identity = Extractors.Identity<string>();
        Assert.Throws<ArgumentException>(() => Extractors.Property<Address, string>("getCity()"));
        Assert.Throws<ArgumentNullException>(() => identity.AtLeast(null));
        Assert.Throws<ArgumentNullException>(() => filter.And(null));
        await Check.ThatAsync(() => cache.QueryAsync(null, 1), Throws.TypeOf<ArgumentNullException>());
        await Check.ThatAsync(() => cache.QueryAsync(filter, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
        await Check.ThatAsync(() => cache.QueryAsync(filter, int.MaxValue), Throws.TypeOf<ArgumentOutOfRangeException>());
        await using var invalid = cache.ScanPagesAsync(0).GetAsyncEnumerator();
        await Check.ThatAsync(() => invalid.MoveNextAsync().AsTask(), Throws.TypeOf<ArgumentOutOfRangeException>());
        await using var overflow = cache.ScanPagesAsync(1, int.MaxValue).GetAsyncEnumerator();
        await Check.ThatAsync(() => overflow.MoveNextAsync().AsTask(), Throws.TypeOf<ArgumentOutOfRangeException>());

        var stop = new CancellationToken(true);
        await using var cancelled = cache.ScanPagesAsync(1).GetAsyncEnumerator(stop);
        await Check.ThatAsync(() => cancelled.MoveNextAsync().AsTask(), Throws.InstanceOf<OperationCanceledException>());
        await Check.ThatAsync(() => cache.QueryAsync(filter, 1, stop), Throws.InstanceOf<OperationCanceledException>());
        await Check.ThatAsync(() => cache.AggregateAsync(Aggregations.Count(), filter, stop),
            Throws.InstanceOf<OperationCanceledException>());
        await Check.ThatAsync(() => cache.AddIndexAsync(identity, true, stop), Throws.InstanceOf<OperationCanceledException>());
        await Check.ThatAsync(() => cache.RemoveIndexAsync(identity, stop), Throws.InstanceOf<OperationCanceledException>());

        await cache.ReleaseAsync();
        await Check.ThatAsync(() => cache.QueryAsync(filter, 1), Throws.TypeOf<ObjectDisposedException>());
        await Check.ThatAsync(() => cache.AggregateAsync(Aggregations.Count()), Throws.TypeOf<ObjectDisposedException>());
        await Check.ThatAsync(() => cache.AddIndexAsync(identity), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public async Task StoredNullIsNeverCoercedToTheDefaultOfANonNullableValueType()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        string name = CacheName;
        var strings = await session.GetCacheAsync<int, string>(name);
        await strings.PutAsync(1, null);
        Assert.IsNull((await strings.QueryAsync(Filters.Always<string>(), 1)).Single().Value);
        await strings.ReleaseAsync();

        var numbers = await session.GetCacheAsync<int, long>(name);
        try
        {
            await Check.ThatAsync(() => numbers.QueryAsync(Filters.Always<long>(), 1),
                Throws.TypeOf<InvalidCastException>());
            await numbers.PutAsync(1, 0L);
            Assert.AreEqual(0L, (await numbers.QueryAsync(Filters.Always<long>(), 1)).Single().Value);
        }
        finally
        {
            await numbers.ClearAsync();
        }
    }

    [Test]
    public async Task IncompatibleKeysAndValuesFailTheWholeQuery()
    {
        string name = CacheName;
        using var peer = CacheFactory.GetCache(name);
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, string>(name);
        var filter = Filters.Always<string>();
        try
        {
            peer[1] = "ok";
            peer["wrong"] = "bad key";
            await Check.ThatAsync(() => cache.QueryAsync(filter, 4), Throws.TypeOf<InvalidCastException>());
            peer.Remove("wrong");
            peer[2] = 2;
            await using var scan = cache.ScanPagesAsync(4).GetAsyncEnumerator();
            await Check.ThatAsync(() => scan.MoveNextAsync().AsTask(), Throws.TypeOf<InvalidCastException>());
            peer.Remove(2);
            Assert.AreEqual("ok", (await cache.QueryAsync(filter, 1)).Single().Value);
        }
        finally
        {
            peer.Clear();
        }
    }

    [TestCase("query")]
    [TestCase("aggregate")]
    [TestCase("index")]
    public async Task LostRepliesDistinguishReadsFromDispatchedIndexMutations(string operation)
    {
        var limit = TimeSpan.FromSeconds(15);
        await using var link = new ConnectionFaultTests.TestLink("15s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long>(CacheName);
        var value = Extractors.Identity<long>();
        var filter = value.GreaterThan(10);
        await cache.PutAsync(1, 15L);
        using var cancel = new CancellationTokenSource();
        try
        {
            var reply = link.HoldReply();
            Task pending = operation switch
            {
                "query" => cache.QueryAsync(filter, 2, cancel.Token),
                "aggregate" => cache.AggregateAsync(Aggregations.Count(), filter, cancel.Token),
                _ => cache.AddIndexAsync(value, false, cancel.Token)
            };
            await reply.WaitAsync(limit);
            cancel.Cancel();
            if (operation == "index")
            {
                await Check.ThatAsync(() => pending.WaitAsync(limit), Throws.TypeOf<UncertainMutationException>());
            }
            else
            {
                await Check.ThatAsync(() => pending.WaitAsync(limit), Throws.InstanceOf<OperationCanceledException>());
            }
        }
        finally
        {
            link.Resume();
            if (operation == "index")
            {
                await cache.RemoveIndexAsync(value);
            }
        }
        await cache.PutAsync(1, 25L);
        Assert.AreEqual(25L, (await cache.QueryAsync(filter, 1)).Single().Value);
        link.Disconnect();
        Check.That(() => cache.IsDestroyed, Is.Null.After(10000, 50));
        Assert.AreEqual(25L, await cache.AggregateAsync(Aggregations.LongSum(), filter));
        Assert.AreEqual(2, link.Connections);
        await cache.ClearAsync();
    }
}
