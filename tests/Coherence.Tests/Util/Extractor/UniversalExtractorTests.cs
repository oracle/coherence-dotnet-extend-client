/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections;
using System.IO;
using System.Threading.Tasks;

using NUnit.Framework;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Cache;
using Tangosol.Util.Filter;
using Tangosol.Util.Processor;

namespace Tangosol.Util.Extractor;

[TestFixture]
public class UniversalExtractorTests
{
    [TestCase("City")]
    [TestCase("city")]
    [TestCase("getCity")]
    [TestCase("getCity()")]
    public void ReadsClrPropertyWithoutChangingWireName(string name)
    {
        var extractor = new UniversalExtractor(name);
        var address = new Address { City = "Boston" };
        Assert.AreEqual("Boston", extractor.Extract(address));
        Assert.AreEqual(name, extractor.Name);
        address.City = null;
        Assert.IsNull(extractor.Extract(address));
        Assert.IsNull(extractor.Extract(null));
    }

    [Test]
    public void ResolvesMembersAndMapsPerRuntimeType()
    {
        var extractor = new UniversalExtractor("getCity()");
        object[] targets = { new Address { City = "A" }, new Location(), new Hashtable { ["city"] = "C" } };
        Parallel.For(0, 500, i =>
        {
            int index = i % targets.Length;
            Assert.AreEqual("ABC"[index].ToString(), extractor.Extract(targets[index]));
        });
        Assert.IsNull(extractor.Extract(new Hashtable()));
        Assert.AreEqual(true, new UniversalExtractor("isActive()").Extract(new Location()));
        Assert.AreEqual(7, new UniversalExtractor("field").Extract(new ReflectionTestType { field = 7 }));
        Assert.AreEqual(2, new UniversalExtractor("GetMethod()").Extract(new ReflectionTestType()));
    }

    [Test]
    public void ResolvesOverloadsAndNullArguments()
    {
        var method = new UniversalExtractor("format()", new object[] { 7 });
        Assert.AreEqual("number 7", method.Extract(new Location()));
        method.Parameters[0] = "x";
        Assert.AreEqual("text x", method.Extract(new Location()));
        method.Parameters[0] = null;
        Assert.AreEqual("text ", method.Extract(new Location()));
        Assert.AreEqual(12, new UniversalExtractor("sum()", new object[] { 5 })
            .Extract(new ReflectionTestType { field = 7 }));
        Assert.Throws<ArgumentException>(() => new UniversalExtractor("sum", new object[] { 5 }));
        Assert.Throws<ArgumentException>(() =>
            new UniversalExtractor("sum()", new object[] { null }).Extract(new ReflectionTestType()));
    }

    [Test]
    public void SelectsMostSpecificMethodAndRejectsAmbiguousNull()
    {
        var target = new Location();
        Assert.AreEqual("string", new UniversalExtractor("kind()", new object[] { "value" }).Extract(target));
        Assert.Throws<ArgumentException>(() =>
            new UniversalExtractor("kind()", new object[] { null }).Extract(target));
        Assert.Throws<ArgumentException>(() =>
            new UniversalExtractor("set_Hidden()", new object[] { "value" }).Extract(target));
    }

    [TestCase("missing")]
    [TestCase("IsActive()")]
    [TestCase("Hidden")]
    [TestCase("Static")]
    [TestCase("Item")]
    [TestCase("Unknown()")]
    public void ReportsMissingOrInaccessibleMember(string name)
    {
        var error = Assert.Throws<ArgumentException>(() => new UniversalExtractor(name).Extract(new Location()));
        NUnit.Framework.Assert.That(error.Message, Does.Contain(name).And.Contain(nameof(Location)));
    }

    [Test]
    public void ExtractsCurrentOriginalOrKeyAfterPofRoundTrip()
    {
        var entry = new CacheEntry("key", "value", "old");
        var key = new UniversalExtractor("substring()", new object[] { 1 }, AbstractExtractor.KEY);
        Assert.AreEqual("ey", key.ExtractFromEntry(entry));
        var context = new ConfigurablePofContext("assembly://Coherence.Tests/Tangosol.Resources/s4hc-test-config.xml");
        using var stream = new MemoryStream();
        context.Serialize(new DataWriter(stream), key);
        stream.Position = 0;
        var copy = (UniversalExtractor) context.Deserialize(new DataReader(stream));
        Assert.AreEqual(key.Name, copy.Name);
        Assert.AreEqual(key.Parameters, copy.Parameters);
        Assert.AreEqual(AbstractExtractor.KEY, copy.Target);
        Assert.AreEqual("ey", copy.ExtractFromEntry(entry));
        Assert.AreEqual("ey", copy.ExtractOriginalFromEntry(entry));

        var value = new UniversalExtractor("substring()", new object[] { 1 });
        Assert.AreEqual("alue", value.ExtractFromEntry(entry));
        Assert.AreEqual("ld", value.ExtractOriginalFromEntry(entry));
    }

    [Test]
    public void LocalViewAndJavaAgreeBeforeAndAfterUpdate()
    {
        using var cache = CacheFactory.GetCache("dist-universal-" + Guid.NewGuid().ToString("N"));
        const string key = "address";
        try
        {
            var address = new Address { City = "Boston" };
            cache[key] = address;
            using var view = new ContinuousQueryCache(cache, AlwaysFilter.Instance, true);
            var city = new UniversalExtractor("city");
            var filter = new EqualsFilter(city, "Boston");
            var getter = new UniversalExtractor("getCity()");
            Assert.IsTrue(view.CacheValues);
            Assert.AreEqual(city.Extract(address), cache.Invoke(key, new ExtractorProcessor(city)));
            Assert.AreEqual(getter.Extract(address), cache.Invoke(key, new ExtractorProcessor(getter)));
            Assert.AreEqual(new[] { key }, view.GetKeys(filter));
            Assert.AreEqual(cache.GetKeys(filter), view.GetKeys(filter));

            cache[key] = new Address { City = "Cambridge" };
            NUnit.Framework.Assert.That(() => view.GetKeys(filter), Is.Empty.After(5000, 25));
            Assert.IsEmpty(cache.GetKeys(filter));
            Assert.AreEqual("Cambridge", city.Extract(view[key]));
            Assert.AreEqual(city.Extract(view[key]), cache.Invoke(key, new ExtractorProcessor(city)));

            var suffix = new UniversalExtractor("substring()", new object[] { 1 }, AbstractExtractor.KEY);
            Assert.AreEqual(suffix.Extract(key), cache.Invoke(key, new ExtractorProcessor(suffix)));
        }
        finally
        {
            cache.Remove(key);
        }
    }

    private sealed class Location
    {
        public string City() => "B";
        public bool IsActive => true;
        public string Hidden { private get; set; }
        public static string Static => "hidden";
        public int this[int key] => key;
        public string Kind(object value) => "object";
        public string Kind(string value) => "string";
        public string Kind(Uri value) => "uri";
        public string Format(int value) => $"number {value}";
        public string Format(string value) => $"text {value}";
    }
}
