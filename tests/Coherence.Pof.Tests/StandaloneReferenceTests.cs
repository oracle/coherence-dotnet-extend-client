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

namespace Tangosol.Data;

[TestFixture]
public class StandaloneReferenceTests
{
    private static PofContextBuilder Models() => PofContext.CreateBuilder().Register<Pair>(1);

    [Test]
    public void ReferencesAreOptInAndOrdinaryStreamsRemainReadable()
    {
        var builder = Models();
        var plain = builder.Build();
        var tracked = builder.EnableReferences().Build();
        var child = new Pair { Left = "one" };
        var parent = new Pair { Left = child, Right = child };
        byte[] untracked = plain.Serialize(parent);
        var copy = tracked.Deserialize<Pair>(untracked)!;
        Assert.AreNotSame(copy.Left, copy.Right);
        Assert.AreEqual("one", ((Pair)copy.Right!).Left);
        byte[] marked = tracked.Serialize(parent);
        var shared = tracked.Deserialize<Pair>(marked)!;
        Assert.AreSame(shared.Left, shared.Right);
        Assert.Throws<NotSupportedException>(() => plain.Deserialize(marked));
        parent.Left = parent;
        Assert.Throws<NotSupportedException>(() => plain.Serialize(parent));

        foreach (object? scalar in new object?[] { null, 12, 123L, true, "abc" })
        {
            Assert.AreEqual(plain.Serialize(scalar), tracked.Serialize(scalar));
            Assert.AreEqual(scalar, tracked.Deserialize(tracked.Serialize(scalar)));
        }
    }

    [Test]
    public void ClassicAndStandaloneCodecsExchangeCyclicGraphs()
    {
        var classic = new Classic.SimplePofContext { IsReferenceEnabled = true };
        classic.RegisterUserType(1, typeof(Pair), new Classic.PortableObjectSerializer(1));
        var context = Models().EnableReferences().Build();
        var parent = new Pair();
        var child = new Pair { Left = parent };
        parent.Left = parent;
        parent.Right = child.Right = child;

        var bytes = SerializationHelper.ToBinary(parent, classic).ToByteArray();
        var payload = PofBinary.Unwrap(bytes, out _);
        Assert.AreEqual(payload.ToArray(), context.Serialize(parent));
        var restored = context.Deserialize<Pair>(payload)!;
        Assert.AreSame(restored, restored.Left);
        var nested = (Pair)restored.Right!;
        Assert.AreSame(restored, nested.Left);
        Assert.AreSame(nested, nested.Right);

        restored.Left = nested;
        var edited = PofBinary.Wrap(context.Serialize(restored));
        var result = (Pair)SerializationHelper.FromBinary(new Binary(edited), classic);
        Assert.AreSame(result.Left, result.Right);
        Assert.AreSame(result, ((Pair)result.Left!).Left);
        Assert.AreSame(result.Left, ((Pair)result.Left!).Right);
    }

    [Test]
    public void IdentityTablesAreScopedToOneOperation()
    {
        var context = Models().EnableReferences(maxReferences: 1).Build();
        var original = new Pair();
        original.Left = original.Right = original;
        var bytes = Convert.FromHexString("5E010100005F01015F0140");
        Parallel.For(0, 100, _ =>
        {
            Assert.AreEqual(bytes, context.Serialize(original));
            var first = context.Deserialize<Pair>(bytes)!;
            var second = context.Deserialize<Pair>(bytes)!;
            Assert.AreNotSame(first, second);
            Assert.AreSame(first, first.Left);
            Assert.AreSame(second, second.Right);
            Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString("5F01")));
        });
    }

    [Test]
    public void IdentityLimitCountsDistinctModelsAndHandlesPackedIds()
    {
        var builder = Models().Register<Wide>(2);
        var limited = builder.EnableReferences(64).Build();
        var allowed = builder.EnableReferences(65).Build();
        var wide = new Wide();
        for (int i = 0; i < wide.Children.Length; i++)
        {
            wide.Children[i] = new Pair();
        }
        wide.Alias = wide.Children[^1];
        var bytes = allowed.Serialize(wide);
        var restored = allowed.Deserialize<Wide>(bytes)!;
        Assert.AreSame(restored.Children[^1], restored.Alias);
        Assert.AreNotSame(restored.Children[^2], restored.Alias);
        Assert.Throws<InvalidDataException>(() => limited.Deserialize(bytes));
        Assert.Throws<InvalidDataException>(() => limited.Serialize(wide));
        Assert.AreEqual(allowed.Serialize(new Pair()), limited.Serialize(new Pair()));
    }

    [Test]
    public void DisallowsEvolvableRegistriesAndInvalidLimitsInEitherBuilderOrder()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Models().EnableReferences(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Models().EnableReferences(-1));
        Assert.Throws<InvalidOperationException>(() => Models().EnableReferences().Register<Evolving>(2).Build());
        Assert.Throws<InvalidOperationException>(() => Models().Register<Evolving>(2, 1).EnableReferences().Build());
        Assert.Throws<InvalidOperationException>(() => Models().RegisterPortableType<Hierarchy>().EnableReferences().Build());
    }

    [TestCase("5F01")]                       // no root definition
    [TestCase("5E00010040")]                 // zero ID
    [TestCase("5E40010040")]                 // negative ID
    [TestCase("5E02010040")]                 // sparse first ID
    [TestCase("5EBFFFFFFF0F010040")]         // huge first ID
    [TestCase("5E014101")]                   // identity on a scalar
    [TestCase("5E0164")]                     // identity on null
    [TestCase("5E015E02010040")]             // identity on a marker
    [TestCase("5E010100005E02410140")]       // identity on a scalar property
    [TestCase("5E01010140")]                 // versioned root
    [TestCase("5E010100005E0201014040")]     // versioned child
    [TestCase("5E010100005E0101004040")]     // duplicate definition
    [TestCase("5E010100005E0301004040")]     // skipped definition
    [TestCase("5E010100005F0240")]           // forward reference
    [TestCase("5E010100005F0040")]           // zero reference
    [TestCase("5E010100005F4040")]           // negative reference
    [TestCase("5E010100005FBFFFFFFF0F40")]   // huge reference
    [TestCase("5E0101000001004040")]         // unmarked user type
    [TestCase("5E010100025F0140")]           // unread reference
    [TestCase("5E010100025E0201004040")]     // unread definition
    [TestCase("5E0101004000")]               // trailing data
    public void RejectsInvalidReferenceGraphs(string hex)
    {
        var context = Models().EnableReferences().Build();
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(hex)));
    }

    [Test]
    public void RejectsUnregisteredModelsAndMarkersInsideAnOrdinaryStream()
    {
        var context = Models().EnableReferences().Build();
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("5E01020040")));
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("5E010100005E0202004040")));
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("0100005E0101004040")));
        Assert.Throws<NotSupportedException>(() => context.Deserialize(Convert.FromHexString("0100005F0140")));
    }

    [Test]
    public void ValidatesNestedReferenceBoundsBeforeRunningConstructors()
    {
        var context = Models().Register<Unreachable>(2).EnableReferences(maxReferences: 2).Build();
        // The third identity exceeds the budget while the second is still being defined.
        var bytes = Convert.FromHexString("5E010200005E020100005E030100404040");
        Assert.Throws<InvalidDataException>(() => context.Deserialize(bytes));
    }

    [Test]
    public void RejectsEveryTruncatedPrefixAndExcessiveNesting()
    {
        var context = Models().EnableReferences().Build();
        var bytes = Convert.FromHexString("5E010100005E020100005F01015F0240015F0240");
        _ = context.Deserialize<Pair>(bytes);
        for (int size = 0; size < bytes.Length; size++)
        {
            Assert.Throws<EndOfStreamException>(() => context.Deserialize(bytes.AsSpan(0, size)));
        }

        var root = new Pair();
        var last = root;
        for (int i = 1; i < 65; i++)
        {
            last.Left = new Pair();
            last = (Pair)last.Left;
        }
        last.Left = root;
        Assert.Throws<InvalidDataException>(() => context.Serialize(root));
        var headers = Enumerable.Range(1, 65)
            .Select(i => "5E" + (i < 64 ? i.ToString("X2") : (i + 64).ToString("X2") + "01") + "010000");
        var wire = string.Concat(headers) + "5F01" + string.Concat(Enumerable.Repeat("40", 65));
        Assert.Throws<InvalidDataException>(() => context.Deserialize(Convert.FromHexString(wire)));
    }

    [Test]
    public void AFailedChildCannotLeaveDanglingReferences()
    {
        var context = Models().Register<SuppressingParent>(2).Register<Broken>(3).EnableReferences().Build();
        Assert.Throws<InvalidOperationException>(() => context.Serialize(new SuppressingParent()));
        Assert.IsNotNull(context.Deserialize<Pair>(context.Serialize(new Pair())));
    }

    private sealed class Pair : IPortableObject, Classic.IPortableObject
    {
        public object? Left { get; set; }
        public object? Right { get; set; }

        public void ReadExternal(IPofReader reader)
        {
            Left = reader.ReadObject(0);
            Right = reader.ReadObject(1);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteObject(0, Left);
            writer.WriteObject(1, Right);
        }

        void Classic.IPortableObject.ReadExternal(Classic.IPofReader reader)
        {
            Left = reader.ReadObject(0);
            Right = reader.ReadObject(1);
        }

        void Classic.IPortableObject.WriteExternal(Classic.IPofWriter writer)
        {
            writer.WriteObject(0, Left);
            writer.WriteObject(1, Right);
        }
    }

    private sealed class Wide : IPortableObject
    {
        public Pair[] Children { get; } = new Pair[64];
        public Pair? Alias { get; set; }

        public void ReadExternal(IPofReader reader)
        {
            for (int i = 0; i < Children.Length; i++)
            {
                Children[i] = (Pair)reader.ReadObject(i)!;
            }
            Alias = (Pair?)reader.ReadObject(Children.Length);
        }

        public void WriteExternal(IPofWriter writer)
        {
            for (int i = 0; i < Children.Length; i++)
            {
                writer.WriteObject(i, Children[i]);
            }
            writer.WriteObject(Children.Length, Alias);
        }
    }

    private class Evolving : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public void ReadExternal(IPofReader reader) {}
        public void WriteExternal(IPofWriter writer) {}
    }

    [PortableType(3, 1)]
    private sealed class Hierarchy : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public void ReadExternal(IPofReader reader) {}
        public void WriteExternal(IPofWriter writer) {}
    }

    private sealed class Unreachable : IPortableObject
    {
        public Unreachable() => throw new InvalidOperationException("Construction before reference validation.");
        public void ReadExternal(IPofReader reader) => throw new InvalidOperationException();
        public void WriteExternal(IPofWriter writer) => throw new InvalidOperationException();
    }

    private sealed class Broken : IPortableObject
    {
        public void ReadExternal(IPofReader reader) {}
        public void WriteExternal(IPofWriter writer) => throw new IOException("Child write failed.");
    }

    private sealed class SuppressingParent : IPortableObject
    {
        public void ReadExternal(IPofReader reader) {}

        public void WriteExternal(IPofWriter writer)
        {
            var child = new Broken();
            try
            {
                writer.WriteObject(0, child);
            }
            catch (IOException)
            {
                // A broken serializer tries to write a reference after losing the definition.
                writer.WriteObject(1, child);
            }
        }
    }
}
