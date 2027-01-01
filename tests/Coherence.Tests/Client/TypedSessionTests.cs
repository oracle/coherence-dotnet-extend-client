/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;

using Legacy = Tangosol.Net;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Exercise the public API against the same servers as the classic client.</summary>
[TestFixture]
public class TypedSessionTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";
    private const string Scoped = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-typed-scoped.xml";

    [Test]
    public async Task BuilderRequiresOneExplicitProvider()
    {
        var builder = Coherence.CreateBuilder();
        await Check.ThatAsync(() => builder.ConnectAsync(), Throws.InvalidOperationException);
        Assert.Throws<ArgumentException>(() => builder.UseExtend(" "));
        builder.UseExtend(Config);
        Assert.Throws<InvalidOperationException>(() => builder.UseExtend(Config));
        await Check.ThatAsync(() => builder.ConnectAsync(new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SessionsShareDataButOwnTheirHandles(bool closeFirst)
    {
        const string name = "dist-typed-isolation";
        string id = Guid.NewGuid().ToString();
        using Legacy.INamedCache classic = Legacy.CacheFactory.GetCache(name);
        await using var first = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var second = await Coherence.CreateBuilder().UseExtend(Scoped).ConnectAsync();
        try
        {
            var left = await first.GetCacheAsync<string, string>(name);
            var right = await second.GetCacheAsync<string, string>(name);
            Assert.AreNotSame(left, right);
            classic[id] = "placed";
            Assert.AreEqual("placed", (await left.GetAsync(id)).Value);
            await left.PutAsync(id, "paid");
            Assert.AreEqual("paid", (await right.GetAsync(id)).Value);

            var closed = closeFirst ? first : second;
            var stale = closeFirst ? left : right;
            var survivor = closeFirst ? right : left;
            await closed.DisposeAsync();
            await closed.DisposeAsync();
            Assert.IsTrue(stale.IsReleased);
            Assert.IsNull(stale.IsDestroyed);
            Assert.IsFalse(survivor.IsReleased);
            Assert.AreEqual(false, survivor.IsDestroyed);
            await Check.ThatAsync(() => stale.GetAsync(id), Throws.TypeOf<ObjectDisposedException>());
            await Check.ThatAsync(() => closed.GetCacheAsync<string, string>(name),
                Throws.TypeOf<ObjectDisposedException>());
            await survivor.PutAsync(id, "shipped");
            Assert.AreEqual("shipped", classic[id]);
            await survivor.RemoveAsync(id);
            Assert.IsFalse(classic.Contains(id));
        }
        finally
        {
            classic.Remove(id);
        }
    }

    [Test]
    public async Task ConcurrentOperationsKeepTheirOwnResponses()
    {
        const string name = "dist-typed-concurrent";
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(name);
        string prefix = Guid.NewGuid().ToString();
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async value =>
        {
            string key = prefix + value;
            try
            {
                await cache.PutAsync(key, value);
                Assert.AreEqual(new CacheValue<int>(true, value), await cache.GetAsync(key));
            }
            finally
            {
                await cache.RemoveAsync(key);
            }
        }));
    }

    [Test]
    public async Task UnsupportedSchemeDoesNotBreakSession()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await Check.ThatAsync(() => session.GetCacheAsync<int, int>("local-test"),
            Throws.TypeOf<NotSupportedException>());
        await using var supported = await session.GetCacheAsync<int, int>("dist-typed-remote");
        Assert.AreEqual("dist-typed-remote", supported.Name);
    }

    [Test]
    public async Task ReusesHandlesAndRejectsTypeConflictsUntilRelease()
    {
        const string name = "dist-typed-reuse";
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var handles = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => session.GetCacheAsync<string, string>(name)));
        Assert.IsTrue(handles.All(handle => ReferenceEquals(handle, handles[0])));
        await Check.ThatAsync(() => session.GetCacheAsync<int, string>(name), Throws.InvalidOperationException);
        await Check.ThatAsync(() => session.GetCacheAsync<string, int>(name), Throws.InvalidOperationException);

        await handles[0].ReleaseAsync();
        var replacement = await session.GetCacheAsync<string, int>(name);
        await handles[0].DisposeAsync();
        string key = Guid.NewGuid().ToString();
        try
        {
            await replacement.PutAsync(key, 0);
            Assert.AreEqual(new CacheValue<int>(true, 0), await replacement.GetAsync(key));
            await Check.ThatAsync(() => handles[0].GetAsync(key), Throws.TypeOf<ObjectDisposedException>());
        }
        finally
        {
            await replacement.RemoveAsync(key);
        }
    }

    [Test]
    public async Task DistinguishesMissingStoredNullAndIncompatibleValues()
    {
        const string name = "dist-typed-presence";
        using Legacy.INamedCache classic = Legacy.CacheFactory.GetCache(name);
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, string>(name);
        string key = Guid.NewGuid().ToString();
        try
        {
            Assert.IsFalse((await cache.GetAsync(key)).Found);
            await cache.PutAsync(key, null);
            Assert.IsTrue(classic.Contains(key));
            Assert.AreEqual(new CacheValue<string>(true, null), await cache.GetAsync(key));
            classic[key] = 42;
            await Check.ThatAsync(() => cache.GetAsync(key), Throws.TypeOf<InvalidCastException>());
            await Check.ThatAsync(() => cache.PutAsync(key, "cancelled", new CancellationToken(true)),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.AreEqual(42, classic[key]);
        }
        finally
        {
            classic.Remove(key);
        }
    }

    [Test]
    public async Task ConditionalMutationsRequirePresenceAndMatchNull()
    {
        const string name = "dist-typed-conditional";
        using var classic = Legacy.CacheFactory.GetCache(name);
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, string>(name);
        string key = Guid.NewGuid().ToString();
        try
        {
            Assert.IsFalse(await cache.TryRemoveAsync(key, null));
            Assert.IsFalse(await cache.TryUpdateAsync(key, "wrong", null));
            Assert.IsFalse(classic.Contains(key));
            Assert.IsTrue(await cache.TryAddAsync(key, null));
            Assert.IsFalse(await cache.TryAddAsync(key, "wrong"));
            Assert.IsFalse(await cache.TryRemoveAsync(key, "wrong"));
            Assert.IsTrue(classic.Contains(key));
            Assert.IsNull(classic[key]);
            Assert.IsTrue(await cache.TryUpdateAsync(key, "paid", null));
            Assert.IsFalse(await cache.TryUpdateAsync(key, "wrong", null));
            Assert.AreEqual("paid", classic[key]);
            Assert.IsTrue(await cache.TryUpdateAsync(key, null, "paid"));
            Assert.IsTrue(await cache.TryRemoveAsync(key, null));
            Assert.IsFalse(classic.Contains(key));

            var cancelled = new CancellationToken(true);
            await Check.ThatAsync(() => cache.TryAddAsync(key, null, cancelled),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.IsFalse(classic.Contains(key));
            Assert.Throws<ArgumentNullException>(() => cache.TryUpdateAsync(null, "a", "b"));
            await cache.ReleaseAsync();
            Assert.Throws<ObjectDisposedException>(() => cache.TryRemoveAsync(key, null));
        }
        finally
        {
            classic.Remove(key);
        }
    }

    [Test]
    public async Task OnlyOneConditionalWriterSucceedsAcrossSessions()
    {
        const string name = "dist-typed-race";
        await using var first = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var second = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var left = await first.GetCacheAsync<string, int>(name);
        var right = await second.GetCacheAsync<string, int>(name);
        string key = Guid.NewGuid().ToString();
        try
        {
            var clients = new[] { left, right };
            var added = await Task.WhenAll(Enumerable.Range(0, 16)
                .Select(i => clients[i % 2].TryAddAsync(key, 0)));
            Assert.AreEqual(1, added.Count(ok => ok));
            var changed = await Task.WhenAll(Enumerable.Range(1, 16)
                .Select(i => clients[i % 2].TryUpdateAsync(key, i, 0)));
            Assert.AreEqual(1, changed.Count(ok => ok));
            int winner = Array.IndexOf(changed, true) + 1;
            Assert.AreEqual(new CacheValue<int>(true, winner), await right.GetAsync(key));
            var removed = await Task.WhenAll(left.TryRemoveAsync(key, winner), right.TryRemoveAsync(key, winner));
            Assert.AreEqual(1, removed.Count(ok => ok));
        }
        finally
        {
            await left.RemoveAsync(key);
        }
    }

    [Test]
    public async Task BulkOperationsPreservePresenceAndValidateTypes()
    {
        string name = "dist-typed-bulk-" + Guid.NewGuid().ToString("N");
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, string>(name);
        using var classic = Legacy.CacheFactory.GetCache(name);
        try
        {
            var input = new Dictionary<int, string> { [1] = "one", [2] = null };
            var cancelled = new CancellationToken(true);
            await Check.ThatAsync(() => cache.PutAllAsync(input, cancelled),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.IsFalse(classic.Contains(1));
            await cache.PutAllAsync(input);
            Assert.AreEqual("one", classic[1]);
            Assert.IsTrue(classic.Contains(2));
            var result = await cache.GetAllAsync(new[] { 2, 3, 1, 2 });
            Assert.AreEqual(2, result.Count);
            Assert.AreEqual("one", result[1]);
            Assert.IsNull(result[2]);
            Assert.IsFalse(result.ContainsKey(3));
            Assert.AreEqual(0, (await cache.GetAllAsync(new[] { 3 })).Count);
            classic[1] = 17;
            await Check.ThatAsync(() => cache.GetAllAsync(new[] { 1, 2 }), Throws.TypeOf<InvalidCastException>());
            await Check.ThatAsync(() => cache.GetAllAsync(Array.Empty<int>(), cancelled),
                Throws.InstanceOf<OperationCanceledException>());
            await cache.PutAllAsync(new Dictionary<int, string>());
            Assert.IsEmpty(await cache.GetAllAsync(Array.Empty<int>()));
            await cache.ReleaseAsync();
            await Check.ThatAsync(() => cache.GetAllAsync(Array.Empty<int>()), Throws.TypeOf<ObjectDisposedException>());
            await Check.ThatAsync(() => cache.PutAllAsync(input), Throws.TypeOf<ObjectDisposedException>());
        }
        finally
        {
            classic.Clear();
        }
    }

    [Test]
    public async Task ExpiryIsAppliedByTheServer()
    {
        const string name = "dist-typed-expiry";
        using var classic = Legacy.CacheFactory.GetCache(name);
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, string>(name);
        string key = Guid.NewGuid().ToString();
        try
        {
            await Check.ThatAsync(() => cache.PutWithExpiryAsync(key, "invalid", TimeSpan.FromTicks(-1)),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.IsFalse(classic.Contains(key));
            await cache.PutWithExpiryAsync(key, "short", TimeSpan.FromMilliseconds(500));
            Assert.AreEqual("short", classic[key]);
            Check.That(() => classic.Contains(key), Is.False.After(10000, 50));
            await cache.PutWithExpiryAsync(key, "shorter", TimeSpan.FromTicks(1));
            Check.That(() => classic.Contains(key), Is.False.After(10000, 50));
            await cache.PutWithExpiryAsync(key, "permanent", Timeout.InfiniteTimeSpan);
            Assert.AreEqual("permanent", classic[key]);
        }
        finally
        {
            classic.Remove(key);
        }
    }

    [Test]
    public async Task UsesClassicKeyAssociationAndSupportsMultipleCacheTypes()
    {
        const string name = "dist-typed-keys";
        using Legacy.INamedCache classic = Legacy.CacheFactory.GetCache(name);
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var orders = await session.GetCacheAsync<OrderKey, string>(name);
        var counts = await session.GetCacheAsync<int, int>("dist-typed-counts");
        var key = new OrderKey(54321);
        try
        {
            await orders.PutAllAsync(new Dictionary<OrderKey, string> { [key] = "bulk" });
            var fetched = await orders.GetAllAsync(new[] { key, new OrderKey(54322) });
            Assert.AreSame(key, fetched.Keys.Single());
            Assert.AreEqual("bulk", fetched[key]);
            await orders.PutAsync(key, "placed");
            Assert.AreEqual("placed", classic[new OrderKey(54321)]);
            classic[key] = "paid";
            Assert.AreEqual("paid", (await orders.GetAsync(key)).Value);
            await counts.PutAsync(1, 2);
            Assert.AreEqual(2, (await counts.GetAsync(1)).Value);
        }
        finally
        {
            classic.Remove(key);
            await counts.RemoveAsync(1);
        }
    }
}
