/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Pof;
using Tangosol.Util;
using Classic = Tangosol.IO.Pof;
using V2 = Tangosol.Test.V2;

namespace Tangosol.Data;

[TestFixture]
public class PortableModelTests
{
    [Test]
    public void ClassicFlatModelRetainsVersionAndUnknownPropertiesAfterOlderEdit()
    {
        var classic = new Classic.SimplePofContext();
        classic.RegisterUserType(81, typeof(EvolvablePortablePerson2), new Classic.PortableObjectSerializer(81));
        classic.RegisterUserType(82, typeof(Address), new Classic.PortableObjectSerializer(82));
        var value = new EvolvablePortablePerson2("initial", new DateTime(2000, 2, 15))
        {
            Nationality = "Canadian",
            PlaceOfBirth = new Address("101 Example St", "Ottawa", "ON", "K1A 0A9")
        };
        var binary = SerializationHelper.ToBinary(value, classic).ToByteArray();
        var raw = PofBinary.Unwrap(binary, out _);
        var context = PofContext.CreateBuilder().Register<NameOnly>(81, 1).Build();
        var old = context.Deserialize<NameOnly>(raw)!;
        Assert.AreEqual("initial", old.Name);
        Assert.AreEqual(2, old.Evolution.GetDataVersion(81));
        Assert.AreEqual(raw.ToArray(), context.Serialize(old));

        // A receive buffer can be returned to its pool as soon as the read completes.
        Array.Clear(binary);
        old.Name = "edited";
        var updated = PofBinary.Wrap(context.Serialize(old));
        var result = (EvolvablePortablePerson2)SerializationHelper.FromBinary(new Binary(updated), classic);
        Assert.AreEqual("edited", result.Name);
        Assert.AreEqual(2, result.DataVersion);
        Assert.AreEqual(value.Nationality, result.Nationality);
        Assert.AreEqual(value.PlaceOfBirth.City, result.PlaceOfBirth.City);
        Assert.AreEqual(value.DOB, result.DOB);
    }

    [Test]
    public void ClassicHierarchyPreservesUnknownAnimalAgeAndEnum()
    {
        var classic = new Classic.SimplePofContext();
        classic.RegisterUserType(1, typeof(V2.Pet), new Classic.PortableTypeSerializer(1, typeof(V2.Pet)));
        classic.RegisterUserType(2, typeof(V2.Dog), new Classic.PortableTypeSerializer(2, typeof(V2.Dog)));
        classic.RegisterUserType(3, typeof(V2.Animal), new Classic.PortableTypeSerializer(3, typeof(V2.Animal)));
        classic.RegisterUserType(5, typeof(Test.Color), new Classic.EnumPofSerializer());
        var value = new V2.Dog("Nadia", 10, "Boxer", Test.Color.Brindle);
        var binary = SerializationHelper.ToBinary(value, classic).ToByteArray();
        var raw = PofBinary.Unwrap(binary, out _);

        var context = PofContext.CreateBuilder().RegisterPortableType<Dog>().Build();
        var dog = context.Deserialize<Dog>(raw)!;
        Assert.AreEqual(value.Name, dog.Name);
        Assert.AreEqual(value.Breed, dog.Breed);
        Assert.AreEqual(2, dog.Evolution.GetDataVersion(1));
        Assert.AreEqual(2, dog.Evolution.GetDataVersion(2));
        Assert.IsNotNull(dog.Evolution.GetDataVersion(3));
        Assert.AreEqual(raw.ToArray(), context.Serialize(dog));
        Array.Clear(binary);
        dog.Name = "Joy";
        dog.Breed = "mixed";
        var updated = PofBinary.Wrap(context.Serialize(dog));
        var result = (V2.Dog)SerializationHelper.FromBinary(new Binary(updated), classic);
        Assert.AreEqual(dog.Name, result.Name);
        Assert.AreEqual(dog.Breed, result.Breed);
        Assert.AreEqual(value.Age, result.Age);
        Assert.AreEqual(value.Color, result.Color);
        Assert.AreEqual(value.Species, result.Species);
    }

    [Test]
    public void IndependentRegistriesUseTheSameIdsWithDifferentTypes()
    {
        var first = PofContext.CreateBuilder().Register<NameOnly>(7, 1).Build();
        var second = PofContext.CreateBuilder().Register<Newer>(7, 4).Build();
        Parallel.For(0, 200, n =>
        {
            var original = new Newer { Name = "start", Future = "future-" + n };
            var older = first.Deserialize<NameOnly>(second.Serialize(original))!;
            older.Name = "edited-" + n;
            var updated = second.Deserialize<Newer>(first.Serialize(older))!;
            Assert.AreEqual(older.Name, updated.Name);
            Assert.AreEqual(original.Future, updated.Future);
            Assert.AreEqual(4, updated.Evolution.GetDataVersion(7));
        });
    }

    [Test]
    public void NewInstancesAndOlderStreamsGainTheImplementationVersion()
    {
        var first = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Build();
        var second = PofContext.CreateBuilder().Register<Newer>(1, 4).Build();
        var name = new NameOnly { Name = "new" };
        Assert.IsNull(name.Evolution.GetDataVersion(1));
        var upgraded = second.Deserialize<Newer>(first.Serialize(name))!;
        Assert.IsNull(upgraded.Future);
        Assert.AreEqual(1, upgraded.Evolution.GetDataVersion(1));
        upgraded.Future = "added";
        var result = first.Deserialize<NameOnly>(second.Serialize(upgraded))!;
        Assert.AreEqual(4, result.Evolution.GetDataVersion(1));
        Assert.AreEqual("added", second.Deserialize<Newer>(first.Serialize(result))!.Future);
    }

    [Test]
    public void RegistryIsFrozenAndRejectsDuplicateOrConflictingRegistrations()
    {
        var builder = PofContext.CreateBuilder().RegisterPortableType<Dog>();
        var initial = builder.Build();
        Assert.Throws<ArgumentException>(() => builder.Register<NameOnly>(1, 1));
        Assert.Throws<ArgumentException>(() => builder.Register<NameOnly>(2, 1));
        Assert.Throws<ArgumentException>(() => builder.Register<Dog>(3, 1));
        Assert.Throws<ArgumentException>(() => builder.RegisterPortableType<NameOnly>());
        Assert.Throws<ArgumentException>(() => builder.RegisterPortableType<Dog>());
        Assert.Throws<ArgumentException>(() => builder.RegisterPortableType<ConflictingDog>());
        Assert.Throws<ArgumentException>(() => builder.Register<Primitives>(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Register<NameOnly>(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Register<NameOnly>(8, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithStringEncoding((PofStringEncoding)99));
        var second = builder.RegisterPortableType<Pet>().Register<NameOnly>(3, 1).Build();
        Assert.Throws<ArgumentException>(() => builder.Register<NameOnly>(4, 1));
        var bytes = second.Serialize(new Pet { Name = "standalone" });
        Assert.AreEqual("standalone", second.Deserialize<Pet>(bytes)!.Name);
        Assert.Throws<NotSupportedException>(() => initial.Deserialize(bytes));
        Assert.Throws<NotSupportedException>(() => initial.Serialize(new Pet()));
        Assert.Throws<InvalidCastException>(() => second.Deserialize<NameOnly>(bytes));
    }

    [Test]
    public void RejectsConflictingIdsAfterReadAndAttemptsToReplaceUnreadData()
    {
        var current = PofContext.CreateBuilder().Register<NameOnly>(8, 1).Build();
        var other = PofContext.CreateBuilder().Register<NameOnly>(9, 1).Build();
        var original = current.Deserialize<NameOnly>(current.Serialize(new NameOnly()))!;
        Assert.Throws<InvalidOperationException>(() => other.Serialize(original));

        var newer = PofContext.CreateBuilder().Register<Newer>(8, 2).Build();
        var bytes = newer.Serialize(new Newer { Name = "A", Future = "preserve" });
        var broken = PofContext.CreateBuilder().Register<Clobber>(8, 1).Build();
        var model = broken.Deserialize<Clobber>(bytes)!;
        Assert.Throws<InvalidOperationException>(() => broken.Serialize(model));
        var plain = PofContext.CreateBuilder().Register<Plain>(8).Build();
        Assert.Throws<InvalidDataException>(() => plain.Deserialize<Plain>(bytes));
    }

    [TestCase(false, (byte)0, (short)0, 0, 0L)]
    [TestCase(true, (byte)255, (short)-1, 22, 22L)]
    [TestCase(true, (byte)22, (short)22, -1, -1L)]
    [TestCase(true, (byte)128, short.MinValue, int.MinValue, long.MinValue)]
    [TestCase(false, (byte)250, short.MaxValue, int.MaxValue, long.MaxValue)]
    public void PrimitiveWidthsAndPresence(bool flag, byte octet, short small, int number, long total)
    {
        var context = PofContext.CreateBuilder().Register<Primitives>(0).Build();
        var first = new Primitives { Flag = flag, Octet = octet, Small = small, Number = number, Total = total };
        var copy = context.Deserialize<Primitives>(context.Serialize(first))!;
        Assert.AreEqual((flag, octet, small, number, total), (copy.Flag, copy.Octet, copy.Small, copy.Number, copy.Total));
        Assert.IsTrue(copy.ExplicitNull);
        Assert.IsFalse(copy.Absent);
        Assert.IsTrue(copy.BoxedZero);
        Assert.IsNull(context.Deserialize<Primitives>(context.Serialize(null)));
        Assert.Throws<InvalidCastException>(() => context.Deserialize<int>(context.Serialize(null)));
    }

    [Test]
    public void RejectsTransientEvolutionPropertyToAvoidSilentlyDroppingFutureFields()
    {
        var context = PofContext.CreateBuilder().Register<Transient>(1, 1).Build();
        Assert.Throws<InvalidOperationException>(() => context.Serialize(new Transient()));
        Assert.Throws<InvalidOperationException>(() => context.Deserialize(Convert.FromHexString("0102016440")));
    }

    [Test]
    public void RejectsRetainedPropertiesMovedBeyondTheNestingLimit()
    {
        var context = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Register<Container>(2).Build();
        var nested = "0101004E014101" + string.Concat(Enumerable.Repeat("5701", 63)) + "6440";
        var bytes = Convert.FromHexString(nested);
        var item = context.Deserialize<NameOnly>(bytes)!;
        Assert.AreEqual(bytes, context.Serialize(item));
        Assert.Throws<InvalidDataException>(() => context.Serialize(new Container { Item = item }));
    }

    [Test]
    public void ReaderAndWriterRejectNegativeDuplicateAndDescendingIndexes()
    {
        var context = PofContext.CreateBuilder().Register<Unordered>(3).Build();
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Serialize(new Unordered { Index = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Serialize(new Unordered { Index = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Serialize(new Unordered { Index = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Deserialize(new byte[] { 3, 0, 0x40 }));
    }

    [Test]
    public void NestedModelsRequireRegistrationAndRejectCycles()
    {
        var context = PofContext.CreateBuilder().Register<Node>(11).Build();
        var child = new Node { Value = "child" };
        var parent = new Node { Value = "parent", Child = child };
        var restored = context.Deserialize<Node>(context.Serialize(parent))!;
        Assert.AreEqual("child", restored.Child!.Value);
        // The root is registered, but the nested object at property 1 is type 12.
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("0B00010C004040")));
        child.Child = parent;
        Assert.Throws<NotSupportedException>(() => context.Serialize(parent));
        child.Child = null;
        for (int i = 0; i < 65; i++)
        {
            parent = new Node { Child = parent };
        }
        Assert.Throws<InvalidDataException>(() => context.Serialize(parent));
    }

    [Test]
    public void NeverConstructsRegisteredModelsInsideUnreadPropertiesOrUnknownLevels()
    {
        var flat = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Register<Unreachable>(3).Build();
        var hierarchy = PofContext.CreateBuilder().RegisterPortableType<Dog>().Register<Unreachable>(3).Build();
        var property = Convert.FromHexString("0101004E01410103004040");
        var level = Convert.FromHexString("0200010101004E014140020201004E0142400303004040");
        Assert.AreEqual(property, flat.Serialize(flat.Deserialize<NameOnly>(property)));
        Assert.AreEqual(level, hierarchy.Serialize(hierarchy.Deserialize<Dog>(level)));
    }

    [Test]
    public void ReaderRejectsEveryTruncationAndTrailingData()
    {
        var context = PofContext.CreateBuilder().RegisterPortableType<Dog>().Build();
        var bytes = context.Serialize(new Dog { Name = "test", Breed = "breed" });
        for (int size = 0; size < bytes.Length; size++)
        {
            Assert.Throws<EndOfStreamException>(() => context.Deserialize(bytes.AsSpan(0, size)));
        }
        Assert.Throws<InvalidDataException>(() => context.Deserialize(bytes.Concat(new byte[] { 0 }).ToArray()));
    }

    [TestCase("5641020102")]                 // uniform Int32 collection
    [TestCase("58030201400240")]             // uniform, unregistered user types
    [TestCase("59030064016A40")]              // sparse array
    [TestCase("5A41030001010240")]            // uniform sparse array
    [TestCase("5C4E0101416A")]                // uniform string keys
    [TestCase("5D4E4101014101")]              // uniform strings and Int32 values
    [TestCase("5300010203040506020708")]      // date/time with offset
    [TestCase("540102030405")]                // day-time interval
    [TestCase("490100")]                      // Decimal128
    [TestCase("46404142434445464748494A4B4C4D4E4F")] // Float128
    public void RetainsUnmappedWireShapesWithoutConstructingObjects(string property)
    {
        var context = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Build();
        var bytes = Convert.FromHexString("0102004E014101" + property + "40");
        var old = context.Deserialize<NameOnly>(bytes)!;
        old.Name = "B";
        Assert.AreEqual("0102004E014201" + property + "40", Convert.ToHexString(context.Serialize(old)));
    }

    [TestCase("014040")]                 // negative data version
    [TestCase("010041")]                 // invalid terminator
    [TestCase("01000064006440")]         // duplicate property
    [TestCase("01000164006440")]         // descending property
    [TestCase("01000158004040")]         // negative uniform array count
    [TestCase("0100015864BFFFFFFF0F40")] // compact tag as a uniform type
    [TestCase("0100015B4040")]           // negative map count
    [TestCase("0100015903026401644040")] // descending sparse indexes
    [TestCase("01000151000000000340")]   // invalid time zone
    public void RejectsInvalidUnknownFieldFraming(string hex)
    {
        var context = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Build();
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [TestCase("020040")]                 // no leaf level
    [TestCase("02000201004040")]         // mismatched leaf ID
    [TestCase("020002020040036440")]     // malformed unknown level
    public void RejectsInvalidHierarchy(string hex)
    {
        var context = PofContext.CreateBuilder().RegisterPortableType<Dog>().Build();
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void RejectsUnknownReferenceMarkersAndExcessiveNesting()
    {
        var context = PofContext.CreateBuilder().Register<NameOnly>(1, 1).Build();
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("0100015E006440")));
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("0100015F0040")));
        var nested = "010001" + string.Concat(Enumerable.Repeat("5701", 65)) + "6440";
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(nested)));
        Assert.Throws<EndOfStreamException>(() => context.Deserialize(Convert.FromHexString("01000157BFFFFFFF0F40")));
    }

    private class NameOnly : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Name { get; set; }
        public virtual void ReadExternal(IPofReader reader) => Name = reader.ReadString(0);
        public virtual void WriteExternal(IPofWriter writer) => writer.WriteString(0, Name);
    }

    private sealed class Container : IPortableObject
    {
        public NameOnly? Item { get; set; }
        public void ReadExternal(IPofReader reader) => Item = (NameOnly?)reader.ReadObject(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteObject(0, Item);
    }

    private sealed class Unreachable : IPortableObject
    {
        public Unreachable() => throw new InvalidOperationException("Attempted to instantiate an unread model.");
        public void ReadExternal(IPofReader reader) => throw new InvalidOperationException();
        public void WriteExternal(IPofWriter writer) => throw new InvalidOperationException();
    }

    private sealed class Transient : IEvolvablePortableObject
    {
        public PofEvolution Evolution => new();
        public void ReadExternal(IPofReader reader) {}
        public void WriteExternal(IPofWriter writer) {}
    }

    private sealed class Newer : NameOnly
    {
        public string? Future { get; set; }

        public override void ReadExternal(IPofReader reader)
        {
            base.ReadExternal(reader);
            Future = reader.ReadString(3);
        }

        public override void WriteExternal(IPofWriter writer)
        {
            base.WriteExternal(writer);
            writer.WriteString(3, Future);
        }
    }

    private sealed class Clobber : NameOnly
    {
        public override void WriteExternal(IPofWriter writer)
        {
            base.WriteExternal(writer);
            writer.WriteString(3, "overwritten");
        }
    }

    private sealed class Plain : IPortableObject
    {
        public void ReadExternal(IPofReader reader) => reader.ReadString(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteString(0, "A");
    }

    [PortableType(1, 1)]
    private class Pet : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Name { get; set; }
        public virtual void ReadExternal(IPofReader reader) => Name = reader.ReadString(0);
        public virtual void WriteExternal(IPofWriter writer) => writer.WriteString(0, Name);
    }

    [PortableType(2, 1)]
    private sealed class Dog : Pet
    {
        public string? Breed { get; set; }
        public override void ReadExternal(IPofReader reader)
        {
            if (reader.UserTypeId == 2)
            {
                Breed = reader.ReadString(0);
            }
            else
            {
                base.ReadExternal(reader);
            }
        }

        public override void WriteExternal(IPofWriter writer)
        {
            if (writer.UserTypeId == 2)
            {
                writer.WriteString(0, Breed);
            }
            else
            {
                base.WriteExternal(writer);
            }
        }
    }

    [PortableType(1, 2)]
    private sealed class ConflictingDog : Pet {}

    private sealed class Primitives : IPortableObject
    {
        public bool Flag { get; set; }
        public byte Octet { get; set; }
        public short Small { get; set; }
        public int Number { get; set; }
        public long Total { get; set; }
        public bool ExplicitNull { get; private set; }
        public bool Absent { get; private set; }
        public bool BoxedZero { get; private set; }

        public void ReadExternal(IPofReader reader)
        {
            Flag = reader.ReadBoolean(0);
            Octet = reader.ReadByte(1);
            Small = reader.ReadInt16(2);
            Number = reader.ReadInt32(3);
            Total = reader.ReadInt64(4);
            ExplicitNull = reader.HasProperty(5) && reader.ReadObject(5) == null;
            Absent = reader.HasProperty(6);
            BoxedZero = reader.ReadObject(7) is 0L;
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteBoolean(0, Flag);
            writer.WriteByte(1, Octet);
            writer.WriteInt16(2, Small);
            writer.WriteInt32(3, Number);
            writer.WriteInt64(4, Total);
            writer.WriteObject(5, null);
            writer.WriteString(6, null);
            writer.WriteObject(7, 0L);
        }
    }

    private sealed class Unordered : IPortableObject
    {
        public int Index { get; set; }
        public void ReadExternal(IPofReader reader)
        {
            reader.ReadObject(0);
            reader.ReadObject(0);
        }
        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteInt32(1, 3);
            writer.WriteString(Index, null);
        }
    }

    private sealed class Node : IPortableObject
    {
        public string? Value { get; set; }
        public Node? Child { get; set; }
        public void ReadExternal(IPofReader reader)
        {
            Value = reader.ReadString(0);
            Child = (Node?)reader.ReadObject(1);
        }
        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Value);
            writer.WriteObject(1, Child);
        }
    }
}
