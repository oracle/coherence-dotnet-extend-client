/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.IO;
using NUnit.Framework;
using Oracle.Coherence.Pof;
using Tangosol.IO.Pof;
using Tangosol.Util;

namespace Tangosol.Data;

[TestFixture]
public class StandalonePofTests
{
    [Test]
    public void ObjectEncodingMatchesClassicIncludingSmallIntegersAndNull()
    {
        var context = new SimplePofContext();
        object[] values =
        {
            null, true, false, byte.MinValue, byte.MaxValue, short.MinValue, short.MaxValue,
            int.MinValue, -8193, -8192, -65, -64, -1, 0, 22, 23, 63, 64, 8191, 8192, int.MaxValue,
            long.MinValue, -1L, 0L, 1L << 62, long.MaxValue, '\0', 'é', '新', '\uffff',
            -0.0f, 1.5f, float.NegativeInfinity, -0.0, -0.5, double.PositiveInfinity,
            "", "coherence", "a\0b🌍", new string('é', 64)
        };
        foreach (object value in values)
        {
            byte[] binary = PofBinary.Wrap(PofScalar.Serialize(value));
            Assert.AreEqual(SerializationHelper.ToBinary(value, context).ToByteArray(), binary);
            var classic = SerializationHelper.FromBinary(new Binary(binary), context);
            var copy = PofScalar.Deserialize(PofBinary.Unwrap(binary, out int? decoration));
            Assert.IsNull(decoration);
            Assert.AreEqual(value, classic);
            Assert.AreEqual(value?.GetType(), classic?.GetType());
            Assert.AreEqual(value, copy);
            Assert.AreEqual(value?.GetType(), copy?.GetType());
        }
    }

    [TestCase(PofStringEncoding.Utf8, "4E07610062F09F8C8D")]
    [TestCase(PofStringEncoding.ModifiedUtf8, "4E0A61C08062EDA0BCEDBC8D")]
    public void MatchesJavaStringKeyProfiles(PofStringEncoding encoding, string hex)
    {
        const string text = "a\0b🌍";
        byte[] bytes = Convert.FromHexString(hex);
        Assert.AreEqual(bytes, PofScalar.Serialize(text, encoding));
        Assert.AreEqual(text, PofScalar.Deserialize(bytes));
        Assert.AreEqual(text, SerializationHelper.ConvertUTF(bytes, 2, bytes.Length - 2));

        string boundaries = "\0\u0001\u007f\u0080\u07ff\u0800\ud7ff\ue000\uffff🌍";
        var payload = PofScalar.Serialize(boundaries, encoding);
        Assert.AreEqual(boundaries, PofScalar.Deserialize(payload));
    }

    [Test]
    public void PreservesJavaCodeUnitsAndCanonicalizesNaNs()
    {
        foreach (char unit in new[] { '\0', '\u007f', '\u0080', '\u07ff', '\u0800', '\ud800', '\udfff', '\uffff' })
        {
            Assert.AreEqual(unit, PofScalar.Deserialize(PofScalar.Serialize(unit)));
        }
        Assert.AreEqual("447FC00000", Convert.ToHexString(PofScalar.Serialize(BitConverter.Int32BitsToSingle(-1))));
        Assert.AreEqual("457FF8000000000000", Convert.ToHexString(PofScalar.Serialize(BitConverter.Int64BitsToDouble(-1))));
        Assert.AreEqual(double.PositiveInfinity, PofScalar.Deserialize(new byte[] { 0x65 }));
        Assert.AreEqual(double.NegativeInfinity, PofScalar.Deserialize(new byte[] { 0x66 }));
        Assert.AreEqual(double.NaN, PofScalar.Deserialize(new byte[] { 0x67 }));
    }

    [TestCase("4D80")]
    [TestCase("4DC080")]
    [TestCase("4DC241")]
    [TestCase("4DE09FBF")]
    [TestCase("4DEFA041")]
    [TestCase("4DF09F8C8D")]
    public void RejectsMalformedJavaCodeUnit(string hex) =>
        Assert.Throws<InvalidDataException>(() => PofScalar.Deserialize(Convert.FromHexString(hex)));

    [TestCase("4DEDA0")]
    [TestCase("44FFFFFF")]
    [TestCase("45FFFFFFFFFFFFFF")]
    public void RejectsTruncatedScalar(string hex) =>
        Assert.Throws<EndOfStreamException>(() => PofScalar.Deserialize(Convert.FromHexString(hex)));

    [TestCase("4E01C0")]
    [TestCase("4E02EDA0")]
    [TestCase("4E03F09F8C")]
    [TestCase("4E01FF")]
    public void RejectsInvalidUtf8(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        Assert.Throws<IOException>(() => PofScalar.Deserialize(bytes));
        Assert.Throws<IOException>(() => SerializationHelper.ConvertUTF(bytes, 2, bytes.Length - 2));
    }

    [Test]
    public void ReadsJavaPofStreamVectors()
    {
        byte[] ReadVector(string name)
        {
            using Stream stream = GetType().Assembly.GetManifestResourceStream("Tangosol.Data.Java." + name + ".data");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        Assert.AreEqual(true, PofScalar.Deserialize(ReadVector("Boolean")));
        Assert.AreEqual("coherence", PofScalar.Deserialize(ReadVector("String")));
        var ints = ReadVector("Int32");
        Assert.AreEqual(255, PofScalar.Deserialize(ints.AsSpan(0, 3)));
        Assert.AreEqual(-12345, PofScalar.Deserialize(ints.AsSpan(3, 4)));
        Assert.AreEqual(int.MaxValue, PofScalar.Deserialize(ints.AsSpan(7)));
        var longs = ReadVector("Int64");
        Assert.AreEqual(-1, PofScalar.Deserialize(longs.AsSpan(0, 1)));
        Assert.AreEqual(long.MaxValue, PofScalar.Deserialize(longs.AsSpan(1)));
    }

    [TestCase(int.MinValue)]
    [TestCase(-12345)]
    [TestCase(0)]
    [TestCase(int.MaxValue)]
    public void DecorationsAreIndependentOfKeyBytes(int decoration)
    {
        var value = SerializationHelper.ToBinary("coherence", new SimplePofContext());
        var decorated = SerializationHelper.DecorateBinary(value, decoration).ToByteArray();
        var raw = PofScalar.Serialize("coherence");
        Assert.AreEqual(decorated, PofBinary.Wrap(raw, decoration));
        Assert.AreEqual(raw, PofBinary.Unwrap(decorated, out int? actual).ToArray());
        Assert.AreEqual(decoration, actual);
    }

    [TestCase("12030215640100")]
    [TestCase("1381080215640100")]
    public void ReturnsOnlyValueBytesFromDecoratedBinary(string hex)
    {
        var payload = PofBinary.Unwrap(Convert.FromHexString(hex), out int? keyDecoration);
        Assert.IsNull(keyDecoration);
        Assert.AreEqual(new byte[] { 0x64 }, payload.ToArray());
        Assert.IsNull(PofScalar.Deserialize(payload));
    }

    [Test]
    public void OpaqueEnvelopeRetainsClassicReferenceIdentity()
    {
        var context = new SimplePofContext { IsReferenceEnabled = true };
        context.RegisterUserType(101, typeof(PortablePerson), new PortableObjectSerializer(101));
        var first = new PortablePerson("A", new DateTime(2000, 1, 1));
        var second = new PortablePerson("B", new DateTime(2000, 1, 1));
        first.Spouse = second;
        second.Spouse = first;

        var raw = PofBinary.Unwrap(SerializationHelper.ToBinary(first, context).ToByteArray(), out _);
        var copy = (PortablePerson)SerializationHelper.FromBinary(new Binary(PofBinary.Wrap(raw, 42)), context);
        Assert.AreSame(copy, copy.Spouse.Spouse);
    }

    [Test]
    public void OpaqueEnvelopeRetainsFutureFieldsThroughClassicEdit()
    {
        var older = new SimplePofContext();
        older.RegisterUserType(101, typeof(EvolvablePortablePerson), new PortableObjectSerializer(101));
        var newer = new SimplePofContext();
        newer.RegisterUserType(101, typeof(EvolvablePortablePerson2), new PortableObjectSerializer(101));
        var person = new EvolvablePortablePerson2("A", new DateTime(2000, 1, 1)) { Nationality = "Canadian" };
        var raw = PofBinary.Unwrap(SerializationHelper.ToBinary(person, newer).ToByteArray(), out _);
        var edited = (EvolvablePortablePerson)SerializationHelper.FromBinary(new Binary(PofBinary.Wrap(raw, 0)), older);
        Assert.IsNotNull(edited.FutureData);
        edited.Name = "B";
        var updated = PofBinary.Unwrap(SerializationHelper.ToBinary(edited, older).ToByteArray(), out _);
        var result = (EvolvablePortablePerson2)SerializationHelper.FromBinary(new Binary(PofBinary.Wrap(updated)), newer);
        Assert.AreEqual("B", result.Name);
        Assert.AreEqual("Canadian", result.Nationality);
        Assert.AreEqual(2, result.DataVersion);
    }

    [TestCase("15")]
    [TestCase("0000")]
    [TestCase("0D0015")]
    [TestCase("1202021564")]
    [TestCase("1301401564")]
    [TestCase("1201031564")]
    public void RejectsMissingOrTruncatedEnvelope(string hex)
    {
        Assert.Throws<InvalidDataException>(() => PofBinary.Unwrap(Convert.FromHexString(hex), out _));
    }

    [TestCase("41BFFFFFFF10")]
    [TestCase("42BFFFFFFFFFFFFFFFFF02")]
    [TestCase("4E0401")]
    [TestCase("4E40")]
    [TestCase("6400")]
    public void RejectsInvalidScalarFraming(string hex)
    {
        Assert.Throws<InvalidDataException>(() => PofScalar.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void RejectsUnsupportedTypesAndTruncation()
    {
        Assert.Throws<NotSupportedException>(() => PofScalar.Serialize(new object()));
        Assert.Throws<NotSupportedException>(() => PofScalar.Deserialize(new byte[] { 0x00 }));
        Assert.Throws<EndOfStreamException>(() => PofScalar.Deserialize(new byte[] { 0x41, 0x80 }));
        Assert.Throws<EndOfStreamException>(() => PofBinary.Unwrap(new byte[] { 0x0d, 0x80 }, out _));
        Assert.Throws<ArgumentException>(() => PofBinary.Wrap(Array.Empty<byte>()));
    }
}
