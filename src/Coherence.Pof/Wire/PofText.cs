/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace Oracle.Coherence.Pof.Wire;

/// <summary>Decode standard UTF-8 and the Java modified UTF-8 used on older POF streams.</summary>
internal static class PofText
{
    /// <summary>UTF-8 without a byte-order mark or replacement characters.</summary>
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Decode a complete byte sequence. Both encodings can occur within a cluster.</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOfAny((byte)0xc0, (byte)0xed) < 0)
        {
            try
            {
                return Utf8.GetString(bytes);
            }
            catch (DecoderFallbackException e)
            {
                throw new IOException("Invalid POF UTF-8.", e);
            }
        }

        // Java modified UTF-8 escapes NUL and encodes each UTF-16 surrogate separately.
        char[] chars = new char[bytes.Length];
        int count = 0;
        while (!bytes.IsEmpty)
        {
            if (bytes is [0xc0, 0x80, ..])
            {
                chars[count++] = '\0';
                bytes = bytes[2..];
            }
            else if (bytes is [0xed, >= 0xa0 and <= 0xbf, >= 0x80 and <= 0xbf, ..])
            {
                chars[count++] = (char)(0xd000 | ((bytes[1] & 0x3f) << 6) | (bytes[2] & 0x3f));
                bytes = bytes[3..];
            }
            else
            {
                if (Rune.DecodeFromUtf8(bytes, out Rune rune, out int consumed) != OperationStatus.Done)
                {
                    throw new IOException("Invalid POF UTF-8.");
                }
                count += rune.EncodeToUtf16(chars.AsSpan(count));
                bytes = bytes[consumed..];
            }
        }
        return new string(chars, 0, count);
    }
}
