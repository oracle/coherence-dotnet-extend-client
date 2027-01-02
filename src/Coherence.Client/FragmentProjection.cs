/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Pof;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Client.Processing;

public static partial class Processors
{
    /// <summary>Read two distinct scalar properties in one server-side Java fragment projection.</summary>
    /// <remarks>
    /// Use <see cref="Extractors.Property{TValue,TProperty}"/> for each property. The tuple follows
    /// the requested order even when Java returns a different map order. Use nullable types for
    /// properties that may be null. Requires a POF deployment with Java's FragmentExtractor and
    /// Fragment types. Extend requires NamedCache protocol v11 or later.
    /// </remarks>
    public static EntryProcessor<TValue, (TFirst First, TSecond Second)> Fragment<TValue, TFirst, TSecond>(
        Extractor<TValue, TFirst> first, Extractor<TValue, TSecond> second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Projection.Name == null || second.Projection.Name == null)
        {
            throw new ArgumentException("Fragment projections require two named properties.");
        }
        if (first.Projection.Name == second.Projection.Name)
        {
            throw new ArgumentException("The two fragment properties must be distinct.", nameof(second));
        }
        RequireScalar(typeof(TFirst));
        RequireScalar(typeof(TSecond));
        return new(new ExtractFragment(first.Projection, second.Projection,
            static (a, b) => (QueryResult.Read<TFirst>(a), QueryResult.Read<TSecond>(b))));
    }

    private static void RequireScalar(Type type)
    {
        Type scalar = Nullable.GetUnderlyingType(type) ?? type;
        if (scalar.IsEnum || Type.GetTypeCode(scalar) is not (TypeCode.Boolean or TypeCode.Byte or TypeCode.Char
            or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64 or TypeCode.Single or TypeCode.Double or TypeCode.String))
        {
            throw new NotSupportedException($"A fragment property must have a supported POF scalar type. Got {type}.");
        }
    }
}

// Fragment is a Java control type, not an application type in the session's POF registry.
internal sealed record ExtractFragment(Projection First, Projection Second, Func<object?, object?, object> Project)
    : ProcessorDefinition(false)
{
    private const int FragmentType = 265;

    internal override ProcessorDecoder Decoder => Decode;

    private object? Decode(ReadOnlySpan<byte> binary, bool batch)
    {
        var payload = PofBinary.Unwrap(binary, out _);
        if (batch)
        {
            // The outer composite emits one row for every requested key, including absent keys.
            Require(ref payload, PofTags.Array);
            Require(ref payload, 1);
        }
        object? result = ReadGuardedResult(ref payload);
        if (!payload.IsEmpty)
        {
            throw new InvalidDataException("Trailing data after a fragment result.");
        }
        return batch ? new[] { result } : result;
    }

    private object? ReadGuardedResult(ref ReadOnlySpan<byte> payload)
    {
        int tag = PackedInteger.Read<int>(ref payload);
        if (tag == PofTags.Null)
        {
            return null;
        }
        if (tag != PofTags.Array)
        {
            throw new InvalidDataException("Expected a projected fragment or a missing mapping.");
        }
        Require(ref payload, 1);
        return new[] { ReadFragment(ref payload) };
    }

    // Fragment.writeExternal writes a map with uniform string keys. Check the
    // exact two-field shape before decoding any values, independent of map order.
    private object ReadFragment(ref ReadOnlySpan<byte> payload)
    {
        Require(ref payload, FragmentType);
        Require(ref payload, 0); // version
        Require(ref payload, 0); // property
        Require(ref payload, PofTags.UniformKeysMap);
        Require(ref payload, PofTags.CharString);
        Require(ref payload, 2);
        string name = PofScalar.ReadString(ref payload);
        object? value = PofScalar.Read(ref payload);
        string otherName = PofScalar.ReadString(ref payload);
        object? otherValue = PofScalar.Read(ref payload);
        Require(ref payload, -1);
        if (name == First.Name && otherName == Second.Name)
        {
            return Project(value, otherValue);
        }
        if (name == Second.Name && otherName == First.Name)
        {
            return Project(otherValue, value);
        }
        throw new InvalidDataException("The Java fragment did not contain the requested properties.");
    }

    private static void Require(ref ReadOnlySpan<byte> payload, int expected)
    {
        if (PackedInteger.Read<int>(ref payload) != expected)
        {
            throw new InvalidDataException("Invalid Java fragment result.");
        }
    }
}
