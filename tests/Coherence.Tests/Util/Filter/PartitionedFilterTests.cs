/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections;
using System.IO;
using System.Linq;

using NUnit.Framework;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Partition;
using Tangosol.Util.Extractor;

namespace Tangosol.Util.Filter;

[TestFixture]
public class PartitionedFilterTests
{
    [Test]
    public void RejectsMissingConfigurationNestedPartitionsAndLocalEvaluation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PartitionSet(0));
        var partitions = new PartitionSet(65);
        var filter = new PartitionedFilter(AlwaysFilter.Instance, partitions);
        Assert.Throws<ArgumentNullException>(() => new PartitionedFilter(null, partitions));
        Assert.Throws<ArgumentNullException>(() => new PartitionedFilter(AlwaysFilter.Instance, null));
        Assert.Throws<ArgumentException>(() => new PartitionedFilter(AlwaysFilter.Instance, new PartitionSet()));
        Assert.Throws<ArgumentException>(() => new PartitionedFilter(filter, partitions));
        Assert.Throws<NotSupportedException>(() => filter.Evaluate("value"));
        Assert.Throws<IndexOutOfRangeException>(() => partitions.Add(65));
    }

    [TestCase(1)]
    [TestCase(64)]
    [TestCase(65)]
    [TestCase(257)]
    public void RoundTripsPartitionBoundariesAndWrappedFilter(int count)
    {
        var partitions = new PartitionSet(count);
        partitions.Add(count - 1);
        var filter = new PartitionedFilter(new RegexFilter(IdentityExtractor.Instance, "yes"), partitions);
        var context = new ConfigurablePofContext("assembly://Coherence.Tests/Tangosol.Resources/s4hc-test-config.xml");
        using var stream = new MemoryStream();
        context.Serialize(new DataWriter(stream), filter);
        stream.Position = 0;
        var copy = (PartitionedFilter) context.Deserialize(new DataReader(stream));
        Assert.AreEqual(filter.Filter, copy.Filter);
        Assert.AreEqual(count, copy.Partitions.PartitionCount);
        Assert.AreEqual(count - 1, copy.Partitions.Next(0));
        Assert.AreEqual(-1, copy.Partitions.Next(count));
        copy.Partitions.Fill();
        Assert.AreEqual(0, copy.Partitions.Next(0));
        Assert.AreEqual(count - 1, copy.Partitions.Next(count - 1));
        Assert.AreEqual(-1, copy.Partitions.Next(count));
    }

    [Test]
    public void JavaPartitionsSplitTheMatchingKeysWithoutOverlap()
    {
        using var cache = CacheFactory.GetCache("dist-partitions-" + Guid.NewGuid().ToString("N"));
        // The fixture uses Coherence's default partition count.
        const int count = 257;
        var even = new PartitionSet(count);
        var odd = new PartitionSet(count);
        for (int i = 0; i < count; i++)
        {
            (i % 2 == 0 ? even : odd).Add(i);
        }

        try
        {
            var entries = new Hashtable();
            for (int i = 0; i < 128; i++)
            {
                entries[i] = new Address { City = i % 2 == 0 ? "Boston" : "East Boston" };
            }
            cache.InsertAll(entries);
            var filter = new RegexFilter(new UniversalExtractor("city"), "Boston");
            var left = cache.GetKeys(new PartitionedFilter(filter, even)).Cast<int>().ToArray();
            var right = cache.GetKeys(new PartitionedFilter(filter, odd)).Cast<int>().ToArray();
            Assert.IsNotEmpty(left);
            Assert.IsNotEmpty(right);
            Assert.IsEmpty(left.Intersect(right));
            NUnit.Framework.Assert.That(left.Concat(right), Is.EquivalentTo(Enumerable.Range(0, 64).Select(i => i * 2)));
        }
        finally
        {
            cache.Clear();
        }
    }
}
