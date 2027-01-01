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
public class StandaloneSequenceTests
{
    private static PofContextBuilder Models() => PofContext.CreateBuilder().Register<Box>(1);

    [Test]
    public void DistinguishesNullAndEmptyContainersFromArraysContainingNull()
    {
        var context = Models().Build();
        Assert.AreEqual("64", Convert.ToHexString(context.Serialize(null)));
        Assert.AreEqual("5700", Convert.ToHexString(context.Serialize(Array.Empty<object>())));
        Assert.AreEqual("5500", Convert.ToHexString(context.Serialize(new List<object?>())));
        var expected = Convert.FromHexString("570164");
        Assert.AreEqual(expected, context.Serialize(new object?[] { null }));
        var decoded = context.Deserialize<object?[]>(expected);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(1, decoded!.Length);
        Assert.IsNull(decoded[0]);
        Assert.Throws<InvalidCastException>(() => context.Deserialize<List<object?>>(expected));
    }

    [Test]
    public void MatchesClassicNestedArraysAndCollectionsInBothDirections()
    {
        var context = Models().Build();
        var classic = new Classic.SimplePofContext();
        var nested = new object?[] { null, true, (short)-1, 1, 0L, "", new object?[] { null } };
        var input = new object?[] { nested, new List<object?> { null, "list", nested } };
        var bytes = SerializationHelper.ToBinary(input, classic).ToByteArray();
        var raw = PofBinary.Unwrap(bytes, out _);
        Assert.AreEqual(raw.ToArray(), context.Serialize(input));
        var values = context.Deserialize<object?[]>(raw)!;
        Assert.AreEqual(input, values);
        var list = (List<object?>)values[1]!;
        var inner = (object?[])list[2]!;
        Assert.AreEqual(typeof(long), inner[4]!.GetType());
        Assert.AreEqual(typeof(short), inner[2]!.GetType());

        inner[3] = 42;
        var output = PofBinary.Wrap(context.Serialize(values));
        var restored = (object[])SerializationHelper.FromBinary(new Binary(output), classic);
        Assert.AreEqual(42, ((object[])((IList)restored[1])[2]!)[3]);
    }

    [Test]
    public void RegisteredModelsAreReadableByValueAndByReference()
    {
        var builder = Models();
        var plain = builder.Build();
        var tracked = builder.EnableReferences(1).Build();
        var child = new Box { Value = "source" };
        var array = new object?[] { child, new List<object?> { child } };
        var original = plain.Serialize(array);
        var untracked = tracked.Deserialize<object?[]>(original)!;
        Assert.AreNotSame(untracked[0], ((List<object?>)untracked[1]!)[0]);

        var encoded = tracked.Serialize(array);
        var shared = tracked.Deserialize<object?[]>(encoded)!;
        Assert.AreSame(shared[0], ((List<object?>)shared[1]!)[0]);
        Assert.Throws<NotSupportedException>(() => plain.Deserialize(encoded));
        Assert.Throws<InvalidDataException>(() => tracked.Serialize(new object[] { child, new Box() }));
    }

    [Test]
    public void ContainersHaveValueSemanticsAndShareTheModelIdentityTable()
    {
        var context = Models().EnableReferences().Build();
        var model = new Box();
        var array = new object?[] { model };
        model.Value = new List<object?> { array, array };
        var bytes = context.Serialize(model);
        var copy = context.Deserialize<Box>(bytes)!;
        var list = (List<object?>)copy.Value!;
        Assert.AreNotSame(list[0], list[1]);
        Assert.AreSame(copy, ((object[])list[0]!)[0]);
        Assert.AreSame(copy, ((object[])list[1]!)[0]);
        Assert.AreEqual(bytes, context.Serialize(copy));
    }

    [Test]
    public void UnknownNestedValuesRemainOpaqueAcrossEvolvableEdits()
    {
        var older = PofContext.CreateBuilder().Register<Older>(9, 1).Build();
        var newer = PofContext.CreateBuilder().Register<Newer>(9, 2).Register<Box>(1).Build();
        var original = new Newer { Name = "before", Future = [new Box { Value = new object?[] { null } }] };
        var bytes = newer.Serialize(original);
        var old = older.Deserialize<Older>(bytes)!;
        Assert.AreEqual(bytes, older.Serialize(old));
        old.Name = "after";
        var updated = newer.Deserialize<Newer>(older.Serialize(old))!;
        Assert.AreEqual("after", updated.Name);
        var box = (Box)updated.Future![0]!;
        Assert.AreEqual(new object?[] { null }, box.Value);
    }

    [Test]
    public void BoundsEveryMaterializedSequenceAndFreezesEachRegistry()
    {
        var builder = Models().WithMaxSequenceLength(1);
        var limited = builder.Build();
        var allowed = builder.WithMaxSequenceLength(2).Build();
        var value = new object[] { new List<object?> { 1, 2 } };
        var bytes = allowed.Serialize(value);
        Assert.Throws<InvalidDataException>(() => limited.Deserialize(bytes));
        Assert.Throws<InvalidDataException>(() => limited.Serialize(value));
        Assert.AreEqual(value, allowed.Deserialize(bytes));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithMaxSequenceLength(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithMaxSequenceLength(int.MaxValue));
        var empty = builder.WithMaxSequenceLength(0).Build();
        Assert.AreEqual(Array.Empty<object>(), empty.Deserialize(empty.Serialize(Array.Empty<object>())));
        Assert.Throws<InvalidDataException>(() => empty.Serialize(new object?[] { null }));
    }

    [Test]
    public void RejectsContainerCyclesAndUnsupportedElementTypes()
    {
        var tracked = Models().EnableReferences().Build();
        var list = new List<object?>();
        var array = new object[] { list };
        list.Add(array);
        Assert.Throws<NotSupportedException>(() => tracked.Serialize(list));
        Assert.Throws<NotSupportedException>(() => tracked.Serialize(array));
        Assert.Throws<NotSupportedException>(() => tracked.Serialize(new int[] { 1 }));
        Assert.Throws<NotSupportedException>(() => tracked.Serialize(new object[] { new object() }));
        Assert.Throws<NotSupportedException>(() => tracked.Deserialize(Convert.FromHexString("5701020040")));
    }

    [TestCase("5740")]                      // negative array size
    [TestCase("55BFFFFFFF0F")]              // oversized collection
    [TestCase("570064")]                    // trailing value
    [TestCase("55015F01")]                  // undefined reference
    [TestCase("57025E010100405E01010040")]   // duplicate definition
    [TestCase("57020100405E01010040")]       // identity after unmarked model
    [TestCase("55025E01010040010040")]       // unmarked model after identity
    [TestCase("5E015700")]                  // container identity
    public void RejectsMalformedSequences(string hex)
    {
        var context = Models().EnableReferences().Build();
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void RejectsTruncatedPrefixesAndDeepContainers()
    {
        var context = Models().EnableReferences().Build();
        var bytes = context.Serialize(new List<object?> { "x", new object[] { new Box(), 3L } });
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.Throws<EndOfStreamException>(() => context.Deserialize(bytes.AsSpan(0, i)));
        }
        object nested = 1;
        for (int i = 0; i < 65; i++)
        {
            nested = new object[] { nested };
        }
        Assert.Throws<InvalidDataException>(() => context.Serialize(nested));
        string deep = string.Concat(Enumerable.Repeat("55015701", 33)) + "64";
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(deep)));
    }

    private sealed class Box : IPortableObject
    {
        public object? Value { get; set; }
        public void ReadExternal(IPofReader reader) => Value = reader.ReadObject(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteObject(0, Value);
    }

    private class Older : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Name { get; set; }
        public virtual void ReadExternal(IPofReader reader) => Name = reader.ReadString(0);
        public virtual void WriteExternal(IPofWriter writer) => writer.WriteString(0, Name);
    }

    private sealed class Newer : Older
    {
        public object?[]? Future { get; set; }
        public override void ReadExternal(IPofReader reader)
        {
            base.ReadExternal(reader);
            Future = (object?[]?)reader.ReadObject(1);
        }

        public override void WriteExternal(IPofWriter writer)
        {
            base.WriteExternal(writer);
            writer.WriteObject(1, Future);
        }
    }
}
