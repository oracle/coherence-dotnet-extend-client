/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Buffers;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>One indexed POF stream. Store values as wire slices until a model actually requests them.</summary>
internal sealed class PofProperties(int typeId, int version)
{
    internal int TypeId { get; } = typeId;
    internal int Version { get; } = version;
    internal SortedDictionary<int, ReadOnlyMemory<byte>> Fields { get; } = new();

    /// <summary>Parse one complete user type, validating all value boundaries before exposing its fields.</summary>
    internal static PofProperties Parse(ReadOnlyMemory<byte> payload, int depth, ReferenceCursor? cursor = null)
    {
        CheckDepth(depth);
        var input = payload.Span;
        int typeId = ReadNonNegative(ref input);
        int version = ReadVersion(ref input, cursor);
        var properties = new PofProperties(typeId, version);
        ReadFields(ref input, depth, payload, properties, cursor);
        if (!input.IsEmpty)
        {
            throw new InvalidDataException("Trailing data after POF user type.");
        }
        return properties;
    }

    // A retained value was validated on receipt, but this model may now be embedded
    // deeper in a different graph. Apply the depth limit at its new location too.
    internal void AddRetained(int index, byte[] bytes, int depth)
    {
        ReadOnlySpan<byte> remaining = bytes;
        SkipValue(ref remaining, depth);
        Fields.Add(index, bytes);
    }

    /// <summary>Encode properties in order, preserving the value bytes of every unknown property.</summary>
    internal byte[] Encode(int identity = 0)
    {
        var output = new ArrayBufferWriter<byte>();
        if (identity != 0)
        {
            Append(PofTags.Identity);
            Append(identity);
        }
        Append(TypeId);
        Append(Version);
        foreach (var (index, value) in Fields)
        {
            Append(index);
            output.Write(value.Span);
        }
        Append(-1);
        return output.WrittenSpan.ToArray();

        void Append(int number)
        {
            int count = PackedInteger.Encode(output.GetSpan(5), number);
            output.Advance(count);
        }
    }

    /// <summary>Bound the call stack for user types, collections and maps, including unread properties.</summary>
    internal static void CheckDepth(int depth)
    {
        if (depth > 64)
        {
            throw new InvalidDataException("POF nesting exceeds 64 levels.");
        }
    }

    private static void ReadFields(ref ReadOnlySpan<byte> input, int depth,
        ReadOnlyMemory<byte> payload = default, PofProperties? properties = null, ReferenceCursor? cursor = null)
    {
        int previous = -1;
        while (true)
        {
            int index = PackedInteger.Read<int>(ref input);
            if (index == -1)
            {
                return;
            }
            if (index <= previous)
            {
                throw new InvalidDataException("POF property indexes must be non-negative and strictly increasing.");
            }
            previous = index;
            int before = input.Length;
            SkipValue(ref input, depth + 1, cursor: cursor);
            properties?.Fields.Add(index, payload.Slice(payload.Length - before, before - input.Length));
        }
    }

    private static int ReadVersion(ref ReadOnlySpan<byte> input, ReferenceCursor? cursor)
    {
        int version = ReadNonNegative(ref input);
        if (cursor != null && version != 0)
        {
            throw new InvalidDataException("Versioned models cannot participate in a POF reference graph.");
        }
        return version;
    }

    private static int ReadNonNegative(ref ReadOnlySpan<byte> input)
    {
        int n = PackedInteger.Read<int>(ref input);
        return n < 0 ? throw new InvalidDataException("Expected a non-negative POF integer.") : n;
    }

    private static void SkipBytes(ref ReadOnlySpan<byte> input, int count)
    {
        if ((uint)count > (uint)input.Length)
        {
            throw new EndOfStreamException("Incomplete POF property.");
        }
        input = input[count..];
    }

    // A property has no length prefix. Walk its actual wire shape to delimit it. This never
    // resolves a CLR type or constructs a model for an unknown field or hierarchy level.
    private static void SkipValue(ref ReadOnlySpan<byte> input, int depth, int? uniformType = null,
        ReferenceCursor? cursor = null)
    {
        CheckDepth(depth);
        int type = uniformType ?? PackedInteger.Read<int>(ref input);
        if (cursor != null)
        {
            if (type == PofTags.Reference)
            {
                cursor.ReadReference(ref input);
                return;
            }
            if (type == PofTags.Identity)
            {
                cursor.ReadDefinition(ref input);
                type = ReadNonNegative(ref input);
            }
            else if (type >= 0)
            {
                cursor.ReadUnmarkedModel();
            }
        }
        switch (type)
        {
            case >= 0:
                ReadVersion(ref input, cursor);
                ReadFields(ref input, depth, cursor: cursor);
                return;
            case PofTags.Boolean:
            case PofTags.Int16:
            case PofTags.Int32:
                PackedInteger.Read<int>(ref input);
                return;
            case PofTags.Int64:
                PackedInteger.Read<long>(ref input);
                return;
            case PofTags.Int128:
                PackedInteger.Read<Int128>(ref input);
                return;
            case PofTags.Float32:
                SkipBytes(ref input, 4);
                return;
            case PofTags.Float64:
                SkipBytes(ref input, 8);
                return;
            case PofTags.Float128:
                SkipBytes(ref input, 16);
                return;
            case PofTags.Decimal32:
            case PofTags.Decimal64:
            case PofTags.Decimal128:
                PackedInteger.Read<Int128>(ref input);
                PackedInteger.Read<int>(ref input);
                return;
            case PofTags.Octet:
                SkipBytes(ref input, 1);
                return;
            case PofTags.Char:
                PofScalar.ReadCharacter(ref input);
                return;
            case PofTags.CharString:
            case PofTags.OctetString:
                int length = PackedInteger.Read<int>(ref input);
                if (length != PofTags.Null)
                {
                    SkipBytes(ref input, length);
                }
                return;
            case PofTags.YearMonthInterval:
                SkipIntegers(ref input, 2);
                return;
            case PofTags.Date:
                SkipIntegers(ref input, 3);
                return;
            case PofTags.TimeInterval:
                SkipIntegers(ref input, 4);
                return;
            case PofTags.DayTimeInterval:
                SkipIntegers(ref input, 5);
                return;
            case PofTags.DateTime:
                SkipIntegers(ref input, 3);
                SkipTime(ref input);
                return;
            case PofTags.Time:
                SkipTime(ref input);
                return;
            case PofTags.Array:
            case PofTags.Collection:
            case PofTags.UniformArray:
            case PofTags.UniformCollection:
                SkipSequence(ref input, depth, type is PofTags.UniformArray or PofTags.UniformCollection, cursor);
                return;
            case PofTags.Map:
            case PofTags.UniformKeysMap:
            case PofTags.UniformMap:
                SkipMap(ref input, depth, type, cursor);
                return;
            case PofTags.SparseArray:
            case PofTags.UniformSparseArray:
                SkipSparseArray(ref input, depth, type == PofTags.UniformSparseArray);
                return;
            case PofTags.Identity:
            case PofTags.Reference:
                throw new NotSupportedException("Object identity and reference markers require a reference-aware codec.");
            case >= PofTags.TinyZero - 22 and <= PofTags.False:
                return; // compact values occupy just the tag
            default:
                throw new NotSupportedException($"Unsupported POF property tag {type}.");
        }
    }

    private static void SkipTime(ref ReadOnlySpan<byte> input)
    {
        SkipIntegers(ref input, 4);
        int zone = ReadNonNegative(ref input);
        if (zone == 2)
        {
            SkipIntegers(ref input, 2);
        }
        else if (zone > 2)
        {
            throw new InvalidDataException("Invalid POF time zone.");
        }
    }

    internal static void CheckSequenceLength(int size, int limit, bool map)
    {
        // A map entry has two tagged values. Also leave room in the offset
        // table for the end of the container, even with a very high limit.
        int capacity = map ? (Array.MaxLength - 1) / 2 : Array.MaxLength - 1;
        if (size > limit || size > capacity)
        {
            throw new InvalidDataException("POF container exceeds its size limit.");
        }
    }

    /// <summary>Index a non-uniform array, collection or map without invoking model constructors.</summary>
    internal static int[] SequenceOffsets(ReadOnlySpan<byte> body, int depth, int limit, ReferenceCursor? cursor,
        bool map)
    {
        var input = body;
        int size = ReadNonNegative(ref input);
        CheckSequenceLength(size, limit, map);
        int count = map ? 2 * size : size;
        // Every value has at least a tag. Check before allocating from an untrusted count.
        if (count > input.Length)
        {
            throw new EndOfStreamException("Incomplete POF container.");
        }
        var offsets = new int[count + 1];
        offsets[0] = body.Length - input.Length;
        for (int i = 0; i < count; i++)
        {
            SkipValue(ref input, depth + 1, cursor: cursor);
            offsets[i + 1] = body.Length - input.Length;
        }
        if (!input.IsEmpty)
        {
            throw new InvalidDataException("Trailing data after a POF container.");
        }
        return offsets;
    }

    private static void SkipSequence(ref ReadOnlySpan<byte> input, int depth, bool uniform, ReferenceCursor? cursor)
    {
        int? element = uniform ? ReadUniformType(ref input) : null;
        int count = ReadNonNegative(ref input);
        if (element == PofTags.Octet)
        {
            SkipBytes(ref input, count);
            return;
        }
        if (count > input.Length)
        {
            throw new EndOfStreamException("Incomplete POF collection or array.");
        }
        for (int i = 0; i < count; i++)
        {
            SkipValue(ref input, depth + 1, element, uniform ? null : cursor);
        }
    }

    private static void SkipMap(ref ReadOnlySpan<byte> input, int depth, int type, ReferenceCursor? cursor)
    {
        int? keys = type == PofTags.Map ? null : ReadUniformType(ref input);
        int? values = type == PofTags.UniformMap ? ReadUniformType(ref input) : null;
        var references = type == PofTags.Map ? cursor : null;
        int entries = ReadNonNegative(ref input);
        if (entries > input.Length / 2)
        {
            throw new EndOfStreamException("Incomplete POF map.");
        }
        for (int i = 0; i < entries; i++)
        {
            SkipValue(ref input, depth + 1, keys, references);
            SkipValue(ref input, depth + 1, values, references);
        }
    }

    private static void SkipSparseArray(ref ReadOnlySpan<byte> input, int depth, bool uniform)
    {
        int? element = uniform ? ReadUniformType(ref input) : null;
        int size = ReadNonNegative(ref input);
        int previous = -1;
        while (true)
        {
            int index = PackedInteger.Read<int>(ref input);
            if (index == -1)
            {
                return;
            }
            if (index <= previous || index >= size)
            {
                throw new InvalidDataException("Invalid sparse POF array index.");
            }
            previous = index;
            SkipValue(ref input, depth + 1, element);
        }
    }

    private static int ReadUniformType(ref ReadOnlySpan<byte> input)
    {
        // Reject compact values as uniform element types. Every accepted element must
        // consume input, even for a maliciously large collection count.
        int type = PackedInteger.Read<int>(ref input);
        if (type <= PofTags.Identity)
        {
            throw new InvalidDataException($"Unsupported uniform POF type {type}.");
        }
        return type;
    }

    private static void SkipIntegers(ref ReadOnlySpan<byte> input, int count)
    {
        for (int i = 0; i < count; i++)
        {
            PackedInteger.Read<int>(ref input);
        }
    }
}
