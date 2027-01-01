/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>Separate the Coherence binary envelope and routing decoration from raw POF bytes.</summary>
public static class PofBinary
{
    /// <summary>Wrap a nonempty POF payload, optionally including an integer key decoration.</summary>
    /// <remarks>Callers supply the routing value. This method does not calculate partition hashes.</remarks>
    public static byte[] Wrap(ReadOnlySpan<byte> payload, int? keyDecoration = null)
    {
        if (payload.IsEmpty)
        {
            throw new ArgumentException("A POF payload must include its type marker.", nameof(payload));
        }

        Span<byte> header = stackalloc byte[7];
        int length = 0;
        if (keyDecoration is int decoration)
        {
            header[length++] = BinaryFormats.IntegerDecoration;
            length += PackedInteger.Encode(header[length..], decoration);
        }
        header[length++] = BinaryFormats.External;
        byte[] binary = new byte[checked(length + payload.Length)];
        header[..length].CopyTo(binary);
        payload.CopyTo(binary.AsSpan(length));
        return binary;
    }

    /// <summary>Return a view of the POF payload and any integer key decoration.</summary>
    /// <remarks>For decorated values only the value component is returned. Other metadata is skipped.</remarks>
    public static ReadOnlySpan<byte> Unwrap(ReadOnlySpan<byte> binary, out int? keyDecoration)
    {
        keyDecoration = null;
        if (!binary.IsEmpty && binary[0] == BinaryFormats.IntegerDecoration)
        {
            binary = binary[1..];
            keyDecoration = PackedInteger.Read<int>(ref binary);
        }
        else if (!binary.IsEmpty && binary[0] is BinaryFormats.Decorated or BinaryFormats.ExtendedDecorated)
        {
            bool extended = binary[0] == BinaryFormats.ExtendedDecorated;
            binary = binary[1..];
            if (binary.IsEmpty)
            {
                throw new EndOfStreamException("Missing decoration mask.");
            }
            long mask = extended ? PackedInteger.Read<long>(ref binary) : binary[0];
            if (!extended)
            {
                binary = binary[1..];
            }
            if ((mask & 1) == 0)
            {
                throw new InvalidDataException("Decorated binary has no value.");
            }
            int length = PackedInteger.Read<int>(ref binary);
            if ((uint)length > (uint)binary.Length)
            {
                throw new InvalidDataException("Invalid decorated value length.");
            }
            binary = binary[..length];
        }
        if (binary.Length < 2 || binary[0] != BinaryFormats.External)
        {
            throw new InvalidDataException("Expected a Coherence serializer marker and a POF payload.");
        }
        return binary[1..];
    }
}
