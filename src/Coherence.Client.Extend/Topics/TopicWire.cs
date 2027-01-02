/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Topics;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Util;

namespace Oracle.Coherence.Client.Extend;

// Java's system topic types belong only to the protocol envelope. The application
// POF context remains session-specific and is used for the embedded values.
internal sealed class TopicWire : SimplePofContext
{
    internal static readonly TopicWire Instance = new();

    internal sealed record PublisherStatus(int Channel, TopicPosition Position);
    internal sealed record Published(int Channel, int Accepted, ILongArray? Results, ILongArray? Errors, string Status);
    internal sealed record Received(ICollection<Binary> Elements, string Status);
    internal sealed record Group(string Name, long Member);
    internal sealed record Subscriber(long Id);
    internal sealed record SeekResult(TopicPosition? Head, TopicPosition? Position);
    // Java Instant uses floor epoch seconds and a non-negative nano adjustment.
    internal sealed record Instant(long Seconds, int Nanos)
    {
        internal static Instant From(DateTimeOffset timestamp) => new(timestamp.ToUnixTimeSeconds(),
            (int)(timestamp.UtcTicks % TimeSpan.TicksPerSecond) * 100);
    }
    internal sealed record PageElement(Binary Binary);
    internal sealed record Committed(int Channel, TopicPosition? Position, string Status);

    private TopicWire()
    {
        RegisterUserType(0, typeof(Exception), new ExceptionPofSerializer());
        RegisterUserType(580, typeof(TopicPosition), Controls.Serializer);
        RegisterUserType(941, typeof(Instant), Controls.Serializer);
    }

    public override IPofSerializer GetPofSerializer(int typeId) => typeId switch
    {
        4 or 540 or 541 or 542 or 545 or 546 or 547 or 560 or 582 or 583 or 589 or 593 or 599 => Controls.Serializer,
        _ => base.GetPofSerializer(typeId)
    };

    private sealed class Controls : IPofSerializer
    {
        internal static readonly Controls Serializer = new();

        public object Deserialize(IPofReader reader)
        {
            if (reader.UserTypeId == 4)
            {
                // A partial seek failure can include server-private subscription
                // keys in property 4. Keep the cause and skip that result map.
                var error = (PortableException)new ExceptionPofSerializer().Deserialize(reader);
                return new RequestIncompleteException(error.Message, error);
            }
            object result = reader.UserTypeId switch
            {
                540 => new PublisherStatus(reader.ReadInt32(0), (TopicPosition)reader.ReadObject(1)),
                541 or 545 or 547 or 583 => reader.ReadString(0), // Java enum name
                542 => new Published(reader.ReadInt32(0), reader.ReadInt32(1), reader.ReadLongArray(2, null),
                    reader.ReadLongArray(3, null), (string)reader.ReadObject(6)),
                546 => new Received(reader.ReadCollection<Binary>(0, null), (string)reader.ReadObject(2)),
                560 => new Group(reader.ReadString(0), reader.ReadInt64(1)),
                580 => new TopicPosition(reader.ReadInt64(0), reader.ReadInt32(1)),
                582 => new Committed(reader.ReadInt32(0), (TopicPosition?)reader.ReadObject(1),
                    (string)reader.ReadObject(2)),
                589 => new SeekResult((TopicPosition?)reader.ReadObject(0), (TopicPosition?)reader.ReadObject(1)),
                593 => new PageElement(reader.ReadBinary(0)),
                599 => new Subscriber(reader.ReadInt64(3)),
                941 => new Instant(reader.ReadInt64(0), reader.ReadInt32(1)),
                _ => throw new InvalidDataException($"Unexpected topic type {reader.UserTypeId}.")
            };
            reader.ReadRemainder();
            return result;
        }

        public void Serialize(IPofWriter writer, object value)
        {
            if (value is Instant instant)
            {
                writer.WriteInt64(0, instant.Seconds);
                writer.WriteInt32(1, instant.Nanos);
            }
            else
            {
                var position = (TopicPosition)value;
                writer.WriteInt64(0, position.Page);
                writer.WriteInt32(1, position.Offset);
            }
            writer.WriteRemainder(null);
        }
    }

    internal static TopicDelivery Decode(Binary element, ISerializer serializer, TopicAssignment receipt)
    {
        // PageElement stores the value and DECO_RSVD_1 (6) in a decorated
        // binary. Its metadata is four packed numbers, outside the POF stream.
        using var input = element.GetReader();
        if (input.ReadByte() != 18 || input.ReadByte() != 0x41)
        {
            throw new InvalidDataException("Expected a decorated PageElement.");
        }
        int length = input.ReadPackedInt32();
        if (length <= 0 || length >= element.Length - input.BaseStream.Position)
        {
            throw new InvalidDataException("Invalid PageElement value size.");
        }
        var value = new Binary(input.ReadBytes(length));
        if (input.ReadPackedInt32() != element.Length - input.BaseStream.Position)
        {
            throw new InvalidDataException("Invalid PageElement metadata size.");
        }
        int channel = input.ReadPackedInt32();
        var position = new TopicPosition(input.ReadPackedInt64(), input.ReadPackedInt32());
        long timestamp = input.ReadPackedInt64();
        if (channel < 0 || position.Page < 0 || position.Offset < 0 || timestamp < 0 ||
            timestamp > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ||
            input.BaseStream.Position != element.Length)
        {
            throw new InvalidDataException("Invalid PageElement metadata.");
        }
        return new TopicDelivery(channel, position, SerializationHelper.FromBinary(value, serializer), receipt)
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
        };
    }
}
