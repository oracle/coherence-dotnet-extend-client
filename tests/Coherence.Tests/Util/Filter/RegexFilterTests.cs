/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.IO;
using System.Text.RegularExpressions;

using NUnit.Framework;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Cache;
using Tangosol.Util.Extractor;

namespace Tangosol.Util.Filter;

[TestFixture]
public class RegexFilterTests
{
    [TestCase("a|abc", "abc", true)]
    [TestCase("a|abc", "abcd", false)]
    [TestCase("a|abc", "xabc", false)]
    [TestCase("abc$", "abc\n", false)]
    [TestCase("", "", true)]
    [TestCase("null", null, true)]
    [TestCase("true", true, true)]
    [TestCase("[0-9]+", 42, true)]
    public void MatchesWholeValue(string pattern, object value, bool expected)
    {
        Assert.AreEqual(expected, new RegexFilter(IdentityExtractor.Instance, pattern).Evaluate(value));
    }

    [Test]
    public void SupportsMemberNamesAndRejectsMalformedPatternsLocally()
    {
        Assert.IsTrue(new RegexFilter("City", "B.*").Evaluate(new Address { City = "Boston" }));
        Assert.Throws<ArgumentNullException>(() => new RegexFilter("City", null));
        Assert.Throws<RegexParseException>(() => new RegexFilter(IdentityExtractor.Instance, "x)|(?:y").Evaluate("x"));
    }

    [Test]
    public void PreservesOriginalExpressionWhenSerializedAfterLocalUse()
    {
        var filter = new RegexFilter(new UniversalExtractor("city"), "(?i)boston|cambridge");
        Assert.IsTrue(filter.Evaluate(new Address { City = "BOSTON" }));
        var context = new ConfigurablePofContext("assembly://Coherence.Tests/Tangosol.Resources/s4hc-test-config.xml");
        using var stream = new MemoryStream();
        context.Serialize(new DataWriter(stream), filter);
        stream.Position = 0;
        var copy = (RegexFilter) context.Deserialize(new DataReader(stream));
        Assert.AreEqual(filter.Value, copy.Value);
        Assert.IsTrue(copy.Evaluate(new Address { City = "Cambridge" }));
        Assert.IsFalse(copy.Evaluate(new Address { City = "East Boston" }));
    }

    [Test]
    public void LocalViewAndJavaAgreeWhenEntriesEnterAndLeaveTheFilter()
    {
        using var cache = CacheFactory.GetCache("dist-regex-" + Guid.NewGuid().ToString("N"));
        var filter = new RegexFilter(new UniversalExtractor("city"), "(?i)bos|boston|null");
        try
        {
            cache["east"] = new Address { City = "East Boston" };
            cache["city"] = new Address { City = "Boston" };
            cache["missing"] = new Address();
            using var view = new ContinuousQueryCache(cache, AlwaysFilter.Instance, true);
            using var matching = new ContinuousQueryCache(cache, filter, true);
            string[] expected = { "city", "missing" };
            NUnit.Framework.Assert.That(cache.GetKeys(filter), Is.EquivalentTo(expected));
            NUnit.Framework.Assert.That(view.GetKeys(filter), Is.EquivalentTo(expected));
            NUnit.Framework.Assert.That(matching.Keys, Is.EquivalentTo(expected));

            cache["city"] = new Address { City = "Cambridge" };
            cache["east"] = new Address { City = "BOSTON" };
            expected = new[] { "east", "missing" };
            NUnit.Framework.Assert.That(cache.GetKeys(filter), Is.EquivalentTo(expected));
            NUnit.Framework.Assert.That(() => view.GetKeys(filter), Is.EquivalentTo(expected).After(5000, 25));
            NUnit.Framework.Assert.That(() => matching.Keys, Is.EquivalentTo(expected).After(5000, 25));
        }
        finally
        {
            cache.Clear();
        }
    }
}
