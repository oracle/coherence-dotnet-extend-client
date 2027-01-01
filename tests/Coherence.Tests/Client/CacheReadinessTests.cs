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
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

[TestFixture]
public class CacheReadinessTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";

    [Test]
    public void ReadyRequestRequiresNegotiatedVersionEleven()
    {
        var protocol = NamedCacheProtocol.Instance;
        var current = protocol.GetMessageFactory(11);
        var request = current.CreateMessage(61);
        Assert.IsInstanceOf<ReadyRequest>(request);
        Assert.AreEqual(61, request.TypeId);
        for (int version = protocol.SupportedVersion; version < 11; version++)
        {
            var legacy = protocol.GetMessageFactory(version);
            Assert.Throws<NotSupportedException>(() => legacy.CreateMessage(61));
            Assert.IsInstanceOf<SizeRequest>(legacy.CreateMessage(SizeRequest.TYPE_ID));
        }
    }

    [Test]
    public async Task ReadinessUsesTheProxyAndReleaseIsLocal()
    {
        const string name = "dist-typed-ready";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        var remote = (RemoteNamedCache)classic.NamedCache;
        var version = remote.Channel.MessageFactory.Version;
        TestContext.WriteLine($"NamedCache protocol v{version}");
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var handle = await session.GetCacheAsync<string, string>(name);
        Assert.IsFalse(handle.IsReleased);
        Assert.AreEqual(false, handle.IsDestroyed);
        await Check.ThatAsync(() => handle.IsReadyAsync(new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>());
        if (version >= 11)
        {
            Assert.IsTrue(await handle.IsReadyAsync());
        }
        else
        {
            await Check.ThatAsync(() => handle.IsReadyAsync(), Throws.TypeOf<NotSupportedException>());
        }

        // An unsupported readiness probe must leave the channel usable.
        Assert.IsFalse((await handle.GetAsync(Guid.NewGuid().ToString())).Found);
        await handle.ReleaseAsync();
        Assert.IsTrue(handle.IsReleased);
        Assert.IsNull(handle.IsDestroyed);
        Assert.IsTrue(classic.IsActive);
        await Check.ThatAsync(() => handle.IsReadyAsync(), Throws.TypeOf<ObjectDisposedException>());
        var replacement = await session.GetCacheAsync<string, string>(name);
        Assert.IsFalse(replacement.IsReleased);
        Assert.AreEqual(false, replacement.IsDestroyed);
    }

    [Test]
    public async Task PeerDestructionDoesNotRecreateTheCacheOnTheOldHandle()
    {
        string name = $"dist-typed-destroy-{Guid.NewGuid():N}";
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var handle = await session.GetCacheAsync<string, string>(name);
        await handle.PutAsync("key", "value");
        var classic = CacheFactory.GetCache(name);
        Assert.AreEqual("value", classic["key"]);
        CacheFactory.DestroyCache(classic);
        Check.That(() => handle.IsDestroyed, Is.True.After(10000, 50));
        Assert.IsFalse(handle.IsReleased);
        await Check.ThatAsync(() => handle.PutAsync("key", "lost"), Throws.InvalidOperationException);
        await handle.ReleaseAsync();
        Assert.IsTrue(handle.IsReleased);
        Assert.AreEqual(true, handle.IsDestroyed);
        var replacement = await session.GetCacheAsync<string, string>(name);
        Assert.AreEqual(false, replacement.IsDestroyed);
        Assert.IsFalse((await replacement.GetAsync("key")).Found);
    }
}
