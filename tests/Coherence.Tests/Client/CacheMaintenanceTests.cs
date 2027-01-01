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
using Tangosol.Net.Cache;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Exercise cluster-wide typed mutations on dedicated fixture caches.</summary>
[TestFixture]
public class CacheMaintenanceTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Test]
    public async Task ClearDeliversDeletesAndTruncateKeepsListenersWithoutDeletes()
    {
        string name = $"dist-typed-empty-{Guid.NewGuid():N}";
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var handle = await session.GetCacheAsync<int, string>(name);
        using var peer = CacheFactory.GetCache(name);
        var listener = new Listener();
        peer.AddCacheListener(listener);
        try
        {
            await handle.PutAsync(1, "clear");
            var cancelled = new CancellationToken(true);
            await Check.ThatAsync(() => handle.ClearAsync(cancelled), Throws.InstanceOf<OperationCanceledException>());
            await Check.ThatAsync(() => handle.TruncateAsync(cancelled), Throws.InstanceOf<OperationCanceledException>());
            Assert.AreEqual("clear", peer[1]);
            await handle.ClearAsync();
            await listener.Removed.Task.WaitAsync(Limit);
            Assert.AreEqual(0, peer.Count);
            await handle.PutAsync(1, "truncate");
            await handle.TruncateAsync();
            Assert.AreEqual(0, peer.Count);
            Assert.AreEqual(false, handle.IsDestroyed);

            // The next insert on the same key is a barrier for earlier deletes.
            await handle.PutAsync(1, "marker");
            await listener.Marker.Task.WaitAsync(Limit);
            Assert.AreEqual(1, listener.Deletes);
        }
        finally
        {
            peer.RemoveCacheListener(listener);
            peer.Clear();
        }
    }

    [Test]
    public async Task DestroyInvalidatesBothPeersAndRejectsStaleHandles()
    {
        string name = $"dist-typed-owner-{Guid.NewGuid():N}";
        await using var first = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var second = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var owner = await first.GetCacheAsync<int, string>(name);
        var peer = await second.GetCacheAsync<int, string>(name);
        await owner.PutAsync(1, "original");
        await Check.ThatAsync(() => owner.DestroyAsync(new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.AreEqual("original", (await peer.GetAsync(1)).Value);

        await owner.DestroyAsync();
        Assert.AreEqual(true, owner.IsDestroyed);
        Assert.IsFalse(owner.IsReleased);
        Check.That(() => peer.IsDestroyed, Is.True.After(10000, 50));
        await Check.ThatAsync(() => owner.DestroyAsync(), Throws.InvalidOperationException);
        await Check.ThatAsync(() => owner.GetAsync(1), Throws.InvalidOperationException);
        await owner.ReleaseAsync();
        Assert.AreEqual(true, owner.IsDestroyed);

        var replacement = await first.GetCacheAsync<int, string>(name);
        Assert.IsFalse((await replacement.GetAsync(1)).Found);
        await replacement.PutAsync(1, "new");
        await Check.ThatAsync(() => owner.DestroyAsync(), Throws.TypeOf<ObjectDisposedException>());
        await Check.ThatAsync(() => peer.DestroyAsync(), Throws.InvalidOperationException);
        Assert.AreEqual("new", (await replacement.GetAsync(1)).Value);
        await replacement.ClearAsync();
    }

    [Test]
    public async Task DestroyRefusesToReconnectByName()
    {
        string name = $"dist-typed-disconnected-destroy-{Guid.NewGuid():N}";
        await using var link = new ConnectionFaultTests.TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var handle = await session.GetCacheAsync<int, string>(name);
        await handle.PutAsync(1, "keep");
        link.Disconnect();
        Check.That(() => handle.IsDestroyed, Is.Null.After(10000, 50));
        await Check.ThatAsync(() => handle.DestroyAsync(), Throws.InvalidOperationException);
        Assert.AreEqual(1, link.Connections);
        Assert.AreEqual("keep", (await handle.GetAsync(1)).Value);
        Assert.AreEqual(2, link.Connections);
        await handle.ClearAsync();
    }

    [Test]
    public async Task LostDestroyConfirmationRetiresHandleWithoutReplayingOnReacquisition()
    {
        string name = $"dist-typed-unconfirmed-destroy-{Guid.NewGuid():N}";
        await using var link = new ConnectionFaultTests.TestLink("15s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var owner = await session.GetCacheAsync<int, string>(name);
        await using var observer = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var peer = await observer.GetCacheAsync<int, string>(name);
        await owner.PutAsync(1, "original");
        Assert.AreEqual("original", (await peer.GetAsync(1)).Value);
        using var cancel = new CancellationTokenSource();
        try
        {
            var reply = link.HoldReply();
            var destroy = owner.DestroyAsync(cancel.Token);
            await reply.WaitAsync(Limit);
            Check.That(() => peer.IsDestroyed, Is.True.After(10000, 50));
            var queued = owner.DestroyAsync();
            cancel.Cancel();
            await Check.ThatAsync(() => destroy.WaitAsync(Limit), Throws.TypeOf<UncertainMutationException>());
            Assert.IsNull(owner.IsDestroyed);
            await Check.ThatAsync(() => queued.WaitAsync(Limit), Throws.InvalidOperationException);
            await Check.ThatAsync(() => owner.PutAsync(1, "late"), Throws.InvalidOperationException);
        }
        finally
        {
            link.Resume();
        }
        await owner.ReleaseAsync();
        await peer.ReleaseAsync();
        var fresh = await observer.GetCacheAsync<int, string>(name);
        await fresh.PutAsync(1, "replacement");
        var replacement = await session.GetCacheAsync<int, string>(name);
        Assert.AreEqual("replacement", (await replacement.GetAsync(1)).Value);
        await replacement.ClearAsync();
    }

    private sealed class Listener : ICacheListener
    {
        public readonly TaskCompletionSource Removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Marker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Deletes;

        public void EntryInserted(CacheEventArgs evt)
        {
            if (Equals("marker", evt.NewValue))
            {
                Marker.TrySetResult();
            }
        }

        public void EntryDeleted(CacheEventArgs evt)
        {
            Interlocked.Increment(ref Deletes);
            Removed.TrySetResult();
        }

        public void EntryUpdated(CacheEventArgs evt) { }
    }
}
