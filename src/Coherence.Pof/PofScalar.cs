/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>Encode and decode one raw POF scalar without a client or type registry.</summary>
/// <remarks>Supported values are null, bool, byte, short, int, long and string.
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
        int tag = PackedInteger.Read<int>(ref payload);
        object? value = tag switch
        {
            PofTags.Null => null,
            PofTags.Boolean => PackedInteger.Read<int>(ref payload) != 0,
            PofTags.Octet => ReadOctet(ref payload),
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
        if (!payload.IsEmpty)
        {
            throw new InvalidDataException("Unexpected bytes after the POF scalar.");
        }
        return value;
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
            if (unit is >= (char)1 and <= (char)127)
            {
                bytes[offset++] = (byte)unit;
            }
            else if (unit <= 0x7ff)
            {
                bytes[offset++] = (byte)(0xc0 | (unit >> 6));
                bytes[offset++] = (byte)(0x80 | (unit & 0x3f));
            }
            else
            {
                bytes[offset++] = (byte)(0xe0 | (unit >> 12));
                bytes[offset++] = (byte)(0x80 | ((unit >> 6) & 0x3f));
                bytes[offset++] = (byte)(0x80 | (unit & 0x3f));
            }
        }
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

    private static string ReadString(ref ReadOnlySpan<byte> payload)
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
