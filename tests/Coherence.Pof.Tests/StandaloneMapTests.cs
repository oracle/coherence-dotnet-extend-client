/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Oracle.Coherence.Pof;
using Tangosol.Util;
using Classic = Tangosol.IO.Pof;

namespace Tangosol.Data;

[TestFixture]
public class StandaloneMapTests
{
    private static PofContextBuilder Models() => PofContext.CreateBuilder().Register<Box>(1);

    [Test]
    public void PreservesEncounterOrderAndDistinguishesMissingFromNull()
    {
        var context = Models().Build();
        var map = new PofMap();
        Assert.AreEqual("5B00", Convert.ToHexString(context.Serialize(map)));
        map.Add(null, null);
        Assert.AreEqual("5B016464", Convert.ToHexString(context.Serialize(map)));
        map.Add("second", "before");
        map.Add(1, "int");
        map.Add(1L, "long");
        map["second"] = "after";
        map["last"] = null;
        Assert.Throws<ArgumentException>(() => map.Add(null, "duplicate"));
        var copy = context.Deserialize<PofMap>(context.Serialize(map))!;
        IReadOnlyDictionary<object?, object?> view = copy;
        Assert.AreEqual(new object?[] { null, "second", 1, 1L, "last" }, view.Keys);
        Assert.AreEqual(new object?[] { null, "after", "int", "long", null }, view.Values);
        Assert.IsTrue(view.TryGetValue(null, out var stored));
        Assert.IsNull(stored);
        Assert.IsTrue(view.ContainsKey("last"));
        Assert.IsFalse(view.TryGetValue("missing", out _));
        Assert.Throws<KeyNotFoundException>(() => _ = view["missing"]);
        Assert.IsTrue(copy.Remove(null));
        Assert.IsFalse(copy.Remove(null));
        Assert.IsFalse(view.ContainsKey(null));
        copy.Clear();
        Assert.AreEqual(0, view.Count);
    }

    [Test]
    public void UsesJavaBoxedNumberEqualityForZeroAndNaNKeys()
    {
        var map = new PofMap
        {
            { 0.0, "double+" }, { -0.0, "double-" }, { 0f, "float+" }, { -0f, "float-" },
            { double.NaN, "double NaN" }, { float.NaN, "float NaN" }
        };
        var context = Models().Build();
        var copy = context.Deserialize<PofMap>(context.Serialize(map))!;
        Assert.AreEqual("double+", copy[0.0]);
        Assert.AreEqual("double-", copy[-0.0]);
        Assert.AreEqual("float+", copy[0f]);
        Assert.AreEqual("float-", copy[-0f]);
        Assert.AreEqual("float NaN", copy[BitConverter.Int32BitsToSingle(0x7fc00001)]);
        Assert.Throws<ArgumentException>(() => copy.Add(BitConverter.Int64BitsToDouble(0x7ff8000000000001), 1));
    }

    [Test]
    public void MatchesClassicDictionaryBytesAndReadsBackNestedEdits()
    {
        var context = Models().Build();
        var classic = new Classic.SimplePofContext();
        var original = new Hashtable
        {
            ["null"] = null,
            [12L] = new object?[] { null, new Hashtable { ["nested"] = "before" } },
            ["list"] = new List<object?> { "text", 12 }
        };
        var source = SerializationHelper.ToBinary(original, classic).ToByteArray();
        var raw = PofBinary.Unwrap(source, out _);
        var copy = context.Deserialize<PofMap>(raw)!;
        Assert.AreEqual(raw.ToArray(), context.Serialize(copy));
        Assert.IsNull(copy["null"]);
        Assert.AreEqual(new object[] { "text", 12 }, copy["list"]);
        var array = (object?[])copy[12L]!;
        ((PofMap)array[1]!)["nested"] = "after";
        var output = PofBinary.Wrap(context.Serialize(copy));
        var restored = (IDictionary)SerializationHelper.FromBinary(new Binary(output), classic);
        Assert.AreEqual("after", ((IDictionary)((object[])restored[12L]!)[1])["nested"]);
        Assert.IsTrue(restored.Contains("null"));
        Assert.IsNull(restored["null"]);
    }

    [Test]
    public void SharesModelIdentitiesAcrossMapBoundariesOnlyWithinOnePayload()
    {
        var builder = Models();
        var plain = builder.Build();
        var tracked = builder.EnableReferences(1).Build();
        var model = new Box { Value = "first" };
        var map = new PofMap { { "model", model } };
        var array = new object[] { map, model, map };
        var untracked = tracked.Deserialize<object[]>(plain.Serialize(array))!;
        Assert.AreNotSame(((PofMap)untracked[0])["model"], untracked[1]);

        model.Value = new PofMap { { null, model } };
        var encoded = tracked.Serialize(array);
        var copy = tracked.Deserialize<object[]>(encoded)!;
        var child = (Box)copy[1];
        Assert.AreNotSame(copy[0], copy[2]);
        Assert.AreSame(child, ((PofMap)copy[0])["model"]);
        Assert.AreSame(child, ((PofMap)copy[2])["model"]);
        Assert.AreSame(child, ((PofMap)child.Value!)[null]);
        Assert.AreNotSame(child, tracked.Deserialize<object[]>(encoded)![1]);
        Assert.Throws<NotSupportedException>(() => plain.Deserialize(encoded));
        Assert.Throws<NotSupportedException>(() => plain.Serialize(array));
    }

    [Test]
    public void RejectsContainerCyclesAndUnsupportedKeyAndContainerTypes()
    {
        var context = Models().EnableReferences().Build();
        var map = new PofMap();
        Assert.Throws<NotSupportedException>(() => map.Add(new Box(), "model"));
        Assert.Throws<NotSupportedException>(() => map.Add(new object[1], "array"));
        Assert.Throws<NotSupportedException>(() => context.Serialize(new Dictionary<int, string>()));
        map[null] = new List<object?> { map };
        Assert.Throws<NotSupportedException>(() => context.Serialize(map));
    }

    [Test]
    public void LimitsMapEntriesSeparatelyFromGraphIdentities()
    {
        var builder = Models().EnableReferences(2);
        var limit = builder.WithMaxSequenceLength(1).Build();
        var map = new PofMap { { "first", new Box() } };
        var bytes = limit.Serialize(map);
        Assert.AreEqual(1, limit.Deserialize<PofMap>(bytes)!.Count);
        var empty = builder.WithMaxSequenceLength(0).Build();
        Assert.AreEqual(0, empty.Deserialize<PofMap>(empty.Serialize(new PofMap()))!.Count);
        Assert.Throws<InvalidDataException>(() => empty.Deserialize(bytes));
        map.Add("second", new Box());
        var nested = new object[] { map };
        var allowed = builder.WithMaxSequenceLength(2).Build();
        var encoded = allowed.Serialize(nested);
        Assert.Throws<InvalidDataException>(() => limit.Serialize(nested));
        Assert.Throws<InvalidDataException>(() => limit.Deserialize(encoded));
        var single = builder.EnableReferences(1).Build();
        Assert.Throws<InvalidDataException>(() => single.Serialize(nested));
        Assert.Throws<InvalidDataException>(() => single.Deserialize(encoded));
    }

    [Test]
    public void APartialMapWriteCannotLeakAnUndefinedModelReference()
    {
        var context = Models().Register<SuppressingParent>(2).EnableReferences().Build();
        Assert.Throws<InvalidOperationException>(() => context.Serialize(new SuppressingParent()));
    }

    [TestCase("5B40")]                         // negative entry count
    [TestCase("5BBFFFFFFF0F")]                 // count overflows offset table
    [TestCase("5B0064")]                       // trailing data
    [TestCase("5B0264646464")]                 // duplicate null
    [TestCase("5B024101646A64")]               // int 1 and compact 1
    [TestCase("5B02447FC0000064447FC0000164")] // distinct NaN payloads, same key
    [TestCase("5B01645F01")]                   // dangling reference
    [TestCase("5B02645E010100406A010040")]     // unmarked model after definition
    [TestCase("5B02640100406A5E01010040")]     // definition after unmarked model
    [TestCase("5E015B00")]                     // identity on a map
    public void RejectsMalformedMaps(string hex)
    {
        var context = Models().EnableReferences().WithMaxSequenceLength(Array.MaxLength - 1).Build();
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void ValidatesKeysBeforeInstantiatingModels()
    {
        var context = PofContext.CreateBuilder().Register<ConstructorTrap>(1).Build();
        var modelKey = Convert.FromHexString("5B0101004064");
        Assert.Throws<NotSupportedException>(() => context.Deserialize(modelKey));
        var duplicateKeyAfterModel = Convert.FromHexString("5B02640100406464");
        Assert.Throws<InvalidDataException>(() => context.Deserialize(duplicateKeyAfterModel));
    }

    [TestCase("5B01570064")]  // array key
    [TestCase("5C4E00")]      // uniform keys
    [TestCase("5D4E4100")]    // uniform keys and values
    public void RejectsUnsupportedMaterializedMaps(string hex)
    {
        var context = Models().Build();
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void RejectsTruncatedPrefixesAndExcessiveNesting()
    {
        var context = Models().EnableReferences().Build();
        var child = new Box { Value = "inner" };
        var map = new PofMap { { "outer", new PofMap { { null, child }, { 1, child } } } };
        var bytes = context.Serialize(map);
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.Throws<EndOfStreamException>(() => context.Deserialize(bytes.AsSpan(0, i)));
        }
        string deep = string.Concat(Enumerable.Repeat("5B0164", 65)) + "64";
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(deep)));
        Assert.Throws<InvalidDataException>(() => OlderContext().Deserialize(Convert.FromHexString($"010201{deep}40")));
    }

    [TestCase("5B010200404E0178")] // user type key absent from old registry
    [TestCase("5C4E01014164")]     // uniform string keys
    [TestCase("5D4E4101014103")]   // uniform string keys and integer values
    public void RetainsUnknownMapsBetweenEditedFieldsWithoutMaterializingThem(string future)
    {
        var context = OlderContext();
        var input = Convert.FromHexString($"0102004E014101{future}026A40");
        var copy = context.Deserialize<Older>(input)!;
        Assert.AreEqual("A", copy.Name);
        Assert.AreEqual(1, copy.Count);
        copy.Name = "B";
        copy.Count = 2;
        Assert.AreEqual(Convert.FromHexString($"0102004E014201{future}026B40"), context.Serialize(copy));
    }

    private static PofContext OlderContext() =>
        PofContext.CreateBuilder().WithMaxSequenceLength(0).Register<Older>(1, 1).Build();

    private sealed class Box : IPortableObject
    {
        public object? Value { get; set; }
        public void ReadExternal(IPofReader reader) => Value = reader.ReadObject(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteObject(0, Value);
    }

    private sealed class SuppressingParent : IPortableObject
    {
        public void ReadExternal(IPofReader reader) => throw new NotSupportedException();

        public void WriteExternal(IPofWriter writer)
        {
            var child = new Box();
            try
            {
                writer.WriteObject(0, new PofMap { { 1, child }, { 2, new object() } });
            }
            catch (NotSupportedException)
            {
                // The child definition belongs to the discarded map.
                writer.WriteObject(1, child);
            }
        }
    }

    private sealed class ConstructorTrap : IPortableObject
    {
        public ConstructorTrap() => throw new InvalidOperationException("A malformed map constructed a model.");
        public void ReadExternal(IPofReader reader) => throw new NotSupportedException();
        public void WriteExternal(IPofWriter writer) => throw new NotSupportedException();
    }

    private sealed class Older : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Name { get; set; }
        public int Count { get; set; }

        public void ReadExternal(IPofReader reader)
        {
            Name = reader.ReadString(0);
            Count = reader.ReadInt32(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Name);
            writer.WriteInt32(2, Count);
        }
    }
}
