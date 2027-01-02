/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Pof;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Client.Topics;

// Full subscriber responses carry Java's decorated PageElement. Decoration 0
// contains an enveloped POF value. Decoration 6 contains four packed integers.
internal static class PagedTopicElement
{
    internal static TopicDelivery Decode(ReadOnlySpan<byte> binary, CacheCodec codec, TopicAssignment receipt)
    {
        if (binary is not [18, 0x41, ..])
        {
            throw new InvalidDataException("Expected a decorated PageElement.");
        }
        var input = binary[2..];
        int size = PackedInteger.Read<int>(ref input);
        if (size <= 0 || size >= input.Length)
        {
            throw new InvalidDataException("Invalid PageElement value size.");
        }
        var value = input[..size];
        input = input[size..];
        int metadata = PackedInteger.Read<int>(ref input);
        if (metadata != input.Length)
        {
            throw new InvalidDataException("Invalid PageElement metadata size.");
        }
        int channel = PackedInteger.Read<int>(ref input);
        long page = PackedInteger.Read<long>(ref input);
        int offset = PackedInteger.Read<int>(ref input);
        long timestamp = PackedInteger.Read<long>(ref input);
        if (channel < 0 || page < 0 || offset < 0 || timestamp < 0 ||
            timestamp > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() || !input.IsEmpty)
        {
            throw new InvalidDataException("Invalid PageElement metadata.");
        }
        return new TopicDelivery(channel, new TopicPosition(page, offset),
            codec.Deserialize(PofBinary.Unwrap(value, out _)), receipt)
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
        };
    }
}
