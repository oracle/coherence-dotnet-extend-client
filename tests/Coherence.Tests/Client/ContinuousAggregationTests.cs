/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Processing;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util.Aggregator;
using Tangosol.Util.Extractor;
using Tangosol.Util.Filter;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

[TestFixture]
public class ContinuousAggregationTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";

    [Test]
    public void Request62RequiresProtocol13()
    {
        var protocol = NamedCacheProtocol.Instance;
        for (int version = protocol.SupportedVersion; version < 13; version++)
        {
            var factory = protocol.GetMessageFactory(version);
            Assert.Throws<NotSupportedException>(() => factory.CreateMessage(62));
            Assert.IsInstanceOf<AggregateFilterRequest>(factory.CreateMessage(52));
        }
        var request = protocol.GetMessageFactory(13).CreateMessage(62);
        Assert.IsInstanceOf<ContinuousAggregationRequest>(request);
        Assert.AreEqual(62, request.TypeId);
    }

    [Test]
    public void AggregationOperationFollowsTheTraceCarrier()
    {
        var channel = new Channel
        {
            MessageFactory = NamedCacheProtocol.Instance.GetMessageFactory(13),
            Serializer = new SimplePofContext()
        };
        var query = (ContinuousAggregationRequest)channel.CreateMessage(62);
        query.Operation = ContinuousAggregationRequest.OperationCode.Query;
        using var trace = new Activity("continuous.query").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var buffer = new MemoryStream();
        var codec = new Codec();
        codec.Encode(channel, query, new DataWriter(buffer));
        var frame = buffer.ToArray();
        using var input = new DataReader(new MemoryStream(frame));
        var reader = new PofStreamReader.UserTypeReader(input, channel,
            input.ReadPackedInt32(), input.ReadPackedInt32());
        Assert.AreEqual(trace.Id, reader.ReadDictionary(3, null)["traceparent"]);
        Assert.AreEqual(3, reader.ReadInt32(4));
        using var copy = new DataReader(new MemoryStream(frame));
        var decoded = (ContinuousAggregationRequest)codec.Decode(channel, copy);
        Assert.AreEqual(query.Operation, decoded.Operation);
    }

    [Test]
    public async Task MaintainedResultsMatchFreshAggregates()
    {
        string name = $"dist-typed-continuous-{Guid.NewGuid():N}";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        int version = ((RemoteNamedCache)classic.NamedCache).Channel.MessageFactory.Version;
        TestContext.WriteLine($"NamedCache protocol v{version}");
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long>(name);
        var cancelled = new CancellationToken(true);
        await Check.ThatAsync(() => cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count(), cancelled),
            Throws.InstanceOf<OperationCanceledException>());
        if (version < 13)
        {
            await Check.ThatAsync(() => cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count()),
                Throws.TypeOf<NotSupportedException>());
            Assert.IsFalse((await cache.GetAsync(1)).Found);
            return;
        }

        await cache.PutAsync(1, 10L);
        await using var count = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
        await using var sum = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.LongSum());
        async Task VerifyAsync()
        {
            Assert.AreEqual(classic.Aggregate(AlwaysFilter.Instance, new Count()), await count.AggregateAsync());
            Assert.AreEqual(classic.Aggregate(AlwaysFilter.Instance, new LongSum(IdentityExtractor.Instance)),
                await sum.AggregateAsync());
        }

        try
        {
            await VerifyAsync();
            await cache.PutAsync(2, 20L);
            await VerifyAsync();
            classic[2] = 25L;
            await VerifyAsync();
            await cache.RemoveAsync(1);
            await VerifyAsync();
            await cache.RemoveAsync(2);
            await VerifyAsync();
            await Check.ThatAsync(() => count.RemoveAsync(cancelled), Throws.InstanceOf<OperationCanceledException>());
            Assert.AreEqual(0, await count.AggregateAsync());
        }
        finally
        {
            await sum.RemoveAsync();
            await Task.WhenAll(count.RemoveAsync(), count.RemoveAsync());
            classic.Clear();
        }
        await Check.ThatAsync(() => count.AggregateAsync(), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public async Task HandlesShareRegistrationButDisposalIsLocal()
    {
        string name = $"dist-typed-owner-{Guid.NewGuid():N}";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        if (((RemoteNamedCache)classic.NamedCache).Channel.MessageFactory.Version < 13)
        {
            return;
        }
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var other = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long>(name);
        var peer = await other.GetCacheAsync<int, long>(name);
        await using var count = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
        await using var owner = await peer.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
        try
        {
            await count.DisposeAsync();
            await Check.ThatAsync(() => count.AggregateAsync(), Throws.TypeOf<ObjectDisposedException>());
            await Check.ThatAsync(() => count.RemoveAsync(), Throws.TypeOf<ObjectDisposedException>());
            await cache.PutAsync(1, 7L);
            Assert.AreEqual(1, await owner.AggregateAsync());
            await using var live = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
            await cache.ReleaseAsync();
            await Check.ThatAsync(() => live.AggregateAsync(), Throws.TypeOf<ObjectDisposedException>());
            Assert.AreEqual(1, await owner.AggregateAsync());
            var replacement = await session.GetCacheAsync<int, long>(name);
            await using var shared = await replacement.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
            await owner.RemoveAsync();
            await Check.ThatAsync(() => shared.AggregateAsync(), Throws.InstanceOf<PortableException>());
        }
        finally
        {
            await owner.RemoveAsync();
            classic.Clear();
        }
    }
}
