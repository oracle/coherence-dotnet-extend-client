/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Query;

namespace Tangosol.Client;

[TestFixture]
public class PartitionFilterTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";

    [Test]
    public async Task JavaHonorsPartitionMasksAndQueryBounds()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await PartitionQueries.VerifyAsync(session, session);
    }

    [Test]
    public void RejectInvalidMaskInputsBeforeDispatch()
    {
        var all = Filters.Always<int>();
        Assert.Throws<ArgumentNullException>(() => PartitionFilters.InPartitions<int>(null, 257, 0));
        Assert.Throws<ArgumentNullException>(() => all.InPartitions(257, null));
        Assert.Throws<ArgumentException>(() => all.InPartitions(257));
        Assert.Throws<ArgumentOutOfRangeException>(() => all.InPartitions(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => all.InPartitions(32768, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => all.InPartitions(257, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => all.InPartitions(257, 0, 257));
        Assert.IsNotNull(all.InPartitions(1, 0));
        Assert.IsNotNull(all.InPartitions(32767, 32766));
    }

    [Test]
    public void PartitionRoutingMustRemainOutermost()
    {
        var predicate = Extractors.Identity<int>().GreaterThan(10);
        var scoped = predicate.InPartitions(257, 1, 2);
        Assert.Throws<InvalidOperationException>(() => scoped.InPartitions(257, 3));
        Assert.Throws<InvalidOperationException>(() => scoped.And(predicate));
        Assert.Throws<InvalidOperationException>(() => predicate.And(scoped));
        Assert.Throws<InvalidOperationException>(() => scoped.Or(predicate));
        Assert.Throws<InvalidOperationException>(() => predicate.Or(scoped));
        Assert.Throws<InvalidOperationException>(() => scoped.Not());
        Assert.IsNotNull(predicate.Not().And(predicate).InPartitions(257, 3));
    }
}
