/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Buffers.Binary;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>Encode and decode one raw POF scalar without a client or type registry.</summary>
/// <remarks>Supported values are null, bool, byte, char, short, int, long, float, double and string.
/// Use <see cref="PofBinary"/> separately for cache binary envelopes.</remarks>
public static class PofScalar
{
    /// <summary>Write an object value with its explicit POF type, including for small numbers.</summary>
    /// <param name="value">A supported scalar or null.</param>
    /// <param name="stringEncoding">Choose the Java writer's encoding for byte-identical string keys.</param>
    public static byte[] Serialize(object? value, PofStringEncoding stringEncoding = PofStringEncoding.Utf8)
    {
        if (stringEncoding is not (PofStringEncoding.Utf8 or PofStringEncoding.ModifiedUtf8))
        {
            throw new ArgumentOutOfRangeException(nameof(stringEncoding));
        }
        // The first packed integer is the type. The second is a value or a byte count.
        Span<byte> prefix = stackalloc byte[11];
        int length = 1;
        switch (value)
        {
            case null:
                PackedInteger.Encode(prefix, PofTags.Null);
                break;
            case bool flag:
                PackedInteger.Encode(prefix, PofTags.Boolean);
                prefix[length++] = flag ? (byte)1 : (byte)0;
                break;
            case byte octet:
                PackedInteger.Encode(prefix, PofTags.Octet);
                prefix[length++] = octet;
                break;
            case char unit:
                PackedInteger.Encode(prefix, PofTags.Char);
                length += WriteCodeUnit(unit, prefix[1..], escapeNull: false);
                break;
            case short number:
                PackedInteger.Encode(prefix, PofTags.Int16);
                length += PackedInteger.Encode(prefix[1..], number);
                break;
            case int number:
                PackedInteger.Encode(prefix, PofTags.Int32);
                length += PackedInteger.Encode(prefix[1..], number);
                break;
            case long number:
                PackedInteger.Encode(prefix, PofTags.Int64);
                length += PackedInteger.Encode(prefix[1..], number);
                break;
            // Java's floatToIntBits and doubleToLongBits use a canonical positive NaN.
            case float number:
                PackedInteger.Encode(prefix, PofTags.Float32);
                BinaryPrimitives.WriteInt32BigEndian(prefix[1..],
                    float.IsNaN(number) ? 0x7fc00000 : BitConverter.SingleToInt32Bits(number));
                length += sizeof(float);
                break;
            case double number:
                PackedInteger.Encode(prefix, PofTags.Float64);
                BinaryPrimitives.WriteInt64BigEndian(prefix[1..],
                    double.IsNaN(number) ? 0x7ff8000000000000L : BitConverter.DoubleToInt64Bits(number));
                length += sizeof(double);
                break;
            case string text:
                PackedInteger.Encode(prefix, PofTags.CharString);
                bool modified = stringEncoding == PofStringEncoding.ModifiedUtf8;
                int count = modified ? ModifiedLength(text) : PofText.Utf8.GetByteCount(text);
                length += PackedInteger.Encode(prefix[1..], count);
                byte[] result = new byte[checked(length + count)];
                prefix[..length].CopyTo(result);
                if (modified)
                {
                    WriteModified(text, result.AsSpan(length));
                }
                else
                {
                    PofText.Utf8.GetBytes(text, result.AsSpan(length));
                }
                return result;
            default:
                throw new NotSupportedException($"Unsupported POF scalar type {value.GetType()}.");
        }
        return prefix[..length].ToArray();
    }

    /// <summary>Read exactly one scalar. Compact integer tags decode to <see cref="int"/>.</summary>
    public static object? Deserialize(ReadOnlySpan<byte> payload)
    {
        object? value = Read(ref payload);
        if (!payload.IsEmpty)
        {
            throw new InvalidDataException("Unexpected bytes after the POF scalar.");
        }
        return value;
    }

    // Control records such as a Java Fragment contain consecutive scalar fields.
    internal static object? Read(ref ReadOnlySpan<byte> payload)
    {
        int tag = PackedInteger.Read<int>(ref payload);
        return tag switch
        {
            PofTags.Null => null,
            PofTags.Boolean => PackedInteger.Read<int>(ref payload) != 0,
            PofTags.Octet => ReadOctet(ref payload),
            PofTags.Char => ReadCharacter(ref payload),
            PofTags.Float32 => BinaryPrimitives.ReadSingleBigEndian(Take(ref payload, sizeof(float))),
            PofTags.Float64 => BinaryPrimitives.ReadDoubleBigEndian(Take(ref payload, sizeof(double))),
            PofTags.PositiveInfinity => double.PositiveInfinity,
            PofTags.NegativeInfinity => double.NegativeInfinity,
            PofTags.NaN => double.NaN,
            PofTags.Int16 => checked((short)PackedInteger.Read<int>(ref payload)),
            PofTags.Int32 => PackedInteger.Read<int>(ref payload),
            PofTags.Int64 => PackedInteger.Read<long>(ref payload),
            PofTags.CharString => ReadString(ref payload),
            PofTags.False => false,
            PofTags.True => true,
            PofTags.EmptyString => string.Empty,
            >= PofTags.TinyZero - 22 and <= PofTags.TinyZero + 1 => PofTags.TinyZero - tag,
            _ => throw new NotSupportedException($"Unsupported POF scalar tag {tag}.")
        };
    }

    private static int ModifiedLength(string text)
    {
        int count = 0;
        foreach (char unit in text)
        {
            count = checked(count + (unit is >= (char)1 and <= (char)127 ? 1 : unit <= 0x7ff ? 2 : 3));
        }
        return count;
    }

    private static void WriteModified(string text, Span<byte> bytes)
    {
        int offset = 0;
        foreach (char unit in text)
        {
            offset += WriteCodeUnit(unit, bytes[offset..], escapeNull: true);
        }
    }

    // A POF char is a single UTF-16 code unit, including a possible unpaired surrogate.
    // It differs from the modified string encoding in the treatment of NUL.
    private static int WriteCodeUnit(char unit, Span<byte> bytes, bool escapeNull)
    {
        if (unit <= 127 && (unit != 0 || !escapeNull))
        {
            bytes[0] = (byte)unit;
            return 1;
        }
        if (unit <= 0x7ff)
        {
            bytes[0] = (byte)(0xc0 | (unit >> 6));
            bytes[1] = (byte)(0x80 | (unit & 0x3f));
            return 2;
        }
        bytes[0] = (byte)(0xe0 | (unit >> 12));
        bytes[1] = (byte)(0x80 | ((unit >> 6) & 0x3f));
        bytes[2] = (byte)(0x80 | (unit & 0x3f));
        return 3;
    }

    internal static char ReadCharacter(ref ReadOnlySpan<byte> payload)
    {
        byte first = ReadOctet(ref payload);
        if (first < 0x80)
        {
            return (char)first;
        }
        if (first is < 0xc2 or >= 0xf0)
        {
            throw new InvalidDataException("Invalid POF character.");
        }
        byte second = ReadOctet(ref payload);
        if ((second & 0xc0) != 0x80 || first == 0xe0 && second < 0xa0)
        {
            throw new InvalidDataException("Invalid POF character.");
        }
        if (first < 0xe0)
        {
            return (char)(((first & 0x1f) << 6) | (second & 0x3f));
        }
        byte third = ReadOctet(ref payload);
        if ((third & 0xc0) != 0x80)
        {
            throw new InvalidDataException("Invalid POF character.");
        }
        return (char)(((first & 0x0f) << 12) | ((second & 0x3f) << 6) | (third & 0x3f));
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> payload, int count)
    {
        if (payload.Length < count)
        {
            throw new EndOfStreamException("Incomplete POF scalar.");
        }
        var value = payload[..count];
        payload = payload[count..];
        return value;
    }

    private static byte ReadOctet(ref ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            throw new EndOfStreamException("Missing POF octet.");
        }
        byte value = payload[0];
        payload = payload[1..];
        return value;
    }

    internal static string ReadString(ref ReadOnlySpan<byte> payload)
    {
        int length = PackedInteger.Read<int>(ref payload);
        if ((uint)length > (uint)payload.Length)
        {
            throw new InvalidDataException("Invalid POF string length.");
        }
        string text = PofText.Decode(payload[..length]);
        payload = payload[length..];
        return text;
    }
}

/// <summary>String format emitted by the Java serializer whose bytes must match.</summary>
public enum PofStringEncoding
{
    /// <summary>Standard UTF-8, the default for current Coherence releases.</summary>
    Utf8,

    /// <summary>Java modified UTF-8, including the legacy encoding of NUL and surrogate pairs.</summary>
    ModifiedUtf8
}
