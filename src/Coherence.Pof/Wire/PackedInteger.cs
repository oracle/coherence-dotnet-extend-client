/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.IO;
using System.Numerics;

namespace Oracle.Coherence.Pof.Wire;

/// <summary>One packed-integer encoding for the classic stream and the standalone codec.</summary>
internal static class PackedInteger
{
    /// <summary>Write up to ten bytes. The sign bit represents a complemented magnitude.</summary>
    internal static int Encode(Span<byte> buffer, long value)
    {
        int first = 0;
        if (value < 0)
        {
            first = 0x40;
            value = ~value;
        }

        int current = first | (int)(value & 0x3f);
        value >>= 6;
        int count = 0;
        while (value != 0)
        {
            buffer[count++] = (byte)(current | 0x80);
            current = (int)(value & 0x7f);
            value >>= 7;
        }
        buffer[count++] = (byte)current;
        return count;
    }

    /// <summary>Preserve the classic writer's virtual single-byte and array write paths.</summary>
    internal static void Write(BinaryWriter writer, long value)
    {
        if (value is >= -64 and <= 63)
        {
            writer.Write((byte)(value < 0 ? 0x40 | ~value : value));
            return;
        }

        byte[] buffer = new byte[value is >= int.MinValue and <= int.MaxValue ? 5 : 10];
        int count = Encode(buffer, value);
        writer.Write(buffer, 0, count);
    }

    /// <summary>Preserve classic narrowing conversions and virtual reads.</summary>
    internal static T Read<T>(BinaryReader reader) where T : IBinaryInteger<T>
    {
        ReadOnlySpan<byte> unused = default;
        return Read<T>(ref unused, reader);
    }

    /// <summary>Read one integer, checking the full width on standalone input.</summary>
    internal static T Read<T>(ref ReadOnlySpan<byte> input, BinaryReader? reader = null)
        where T : IBinaryInteger<T>
    {
        int current = NextByte(ref input, reader);
        bool negative = (current & 0x40) != 0;
        T value = T.CreateChecked(current & 0x3f);
        for (int shift = 6; (current & 0x80) != 0; shift += 7)
        {
            current = NextByte(ref input, reader);
            if (reader == null)
            {
                // The last byte has four data bits for Int32, one for Int64.
                int available = value.GetByteCount() * 8 - 1 - shift;
                if (available < 7 && current >= 1 << available)
                {
                    throw new InvalidDataException("Packed integer exceeds the declared POF width.");
                }
            }
            value |= T.CreateChecked(current & 0x7f) << shift;
        }
        return negative ? ~value : value;
    }

    /// <summary>Consume a byte from either input, without prefetching the next value.</summary>
    private static byte NextByte(ref ReadOnlySpan<byte> input, BinaryReader? reader)
    {
        if (reader != null)
        {
            return reader.ReadByte();
        }
        if (input.IsEmpty)
        {
            throw new EndOfStreamException("Missing packed integer byte.");
        }
        byte next = input[0];
        input = input[1..];
        return next;
    }
}
