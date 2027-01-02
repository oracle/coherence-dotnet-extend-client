/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Topics;
using Oracle.Coherence.Pof;
using Wire = Oracle.Coherence.Client.Grpc.Protocol.Topic;
using Request = Oracle.Coherence.Client.Grpc.Protocol.Topic.TopicServiceRequestType;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcTopic
{
    private sealed partial class Subscriber
    {
        // Simple and full readers negotiate the same service protocol. Only
        // the initialized full reader polls the channel directly after seek.
        public bool SupportsSeek => full && binding.IsOpen && !binding.TopicRetired &&
            stream.IsOpen && !stream.TopicRetired;

        public bool SupportsTimestampSeek => SupportsSeek;

        internal async Task InitializeAsync(CancellationToken token)
        {
            var init = await stream.TopicRequestAsync(Request.InitializeSubscription,
                new Wire.InitializeSubscriptionRequest(),
                message => message.Unpack<Wire.InitializeSubscriptionResponse>(), token).ConfigureAwait(false);
            if (init.Heads.Count == 0 || selection.Any(channel => channel >= init.Heads.Count) ||
                init.Timestamp is not { Seconds: >= 0, Nanos: >= 0 and < 1_000_000_000 } ||
                (anonymous ? init.SubscriptionId != 0 : init.SubscriptionId <= 0))
            {
                throw new InvalidDataException("Invalid topic subscription initialization.");
            }
            foreach (var head in init.Heads) ReadPosition(head, boundary: true);

            // Java's anonymous connector has no durable subscription. Sending
            // EnsureSubscription with its synthetic ID zero is invalid.
            if (!anonymous)
            {
                var ensure = new Wire.EnsureSubscriptionRequest { SubscriptionId = init.SubscriptionId };
                if (!await stream.TopicRequestAsync(Request.EnsureSubscription, ensure,
                    message => message.Unpack<BoolValue>().Value, token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The server did not confirm the subscription.");
                }
            }
        }

        private void RequireFull()
        {
            if (!full) throw new NotSupportedException("This operation requires a full subscriber.");
        }

        // The shared subscriber serializes an ownership query and the operation.
        // The writer checks that exact assignment again before dispatch.
        private object CheckedOwner(int channel)
        {
            RequireFull();
            var owner = _ownership?.Owner(channel);
            if (owner == null || owner != stream.TopicOwner(channel))
            {
                throw new InvalidOperationException("Channel ownership changed before dispatch.");
            }
            return owner;
        }

        private static TopicPosition? ReadPosition(Wire.TopicPosition? source, bool boundary = false)
        {
            var p = source?.Position?.Unpack<Wire.PagedPosition>()
                ?? throw new InvalidDataException("Missing paged topic position.");
            if (p.Page == -1 && p.Offset == int.MaxValue) return null; // PagedPosition.NULL_POSITION
            if (p.Page < 0 || p.Offset < (boundary ? -1 : 0))
            {
                throw new InvalidDataException("Invalid paged topic position.");
            }
            return new TopicPosition(p.Page, p.Offset);
        }

        public async Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(int[] channels, CancellationToken token)
        {
            // The Java connector dereferences a missing page for channels
            // that have never had a value. Ask only about populated channels.
            var tails = await GetTailsAsync(token).ConfigureAwait(false);
            var active = channels.Where(tails.ContainsKey).ToArray();
            if (active.Length == 0) return new Dictionary<int, TopicPosition>();
            return await PositionsAsync(Request.GetSubscriberHeads, active, token).ConfigureAwait(false);
        }

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken token) =>
            PositionsAsync(Request.GetTails, null, token);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken token) =>
            PositionsAsync(Request.GetLastCommited, null, token);

        private async Task<IReadOnlyDictionary<int, TopicPosition>> PositionsAsync(Request type, int[]? channels,
            CancellationToken token)
        {
            RequireFull();
            var request = channels == null ? null : new CollectionOfInt32 { Values = { channels } };
            var result = await stream.TopicRequestAsync(type, request,
                message => message.Unpack<Wire.MapOfChannelAndPosition>(), token).ConfigureAwait(false);
            var positions = new Dictionary<int, TopicPosition>();
            foreach (var (channel, wire) in result.Positions)
            {
                if (channel < 0 || channels != null && !channels.Contains(channel))
                {
                    throw new InvalidDataException("Unexpected subscriber position channel.");
                }
                // An empty poll can create a page without publishing an element.
                // Its offset -1 is a valid head boundary, but there is no tail.
                var position = ReadPosition(wire, boundary: type is Request.GetSubscriberHeads or Request.GetTails);
                if (position == null || type == Request.GetTails && position.Offset == -1) continue;
                positions.Add(channel, position);
            }
            return positions;
        }

        public Task HeartbeatAsync(CancellationToken token)
        {
            RequireFull();
            // false requests synchronous completion from the connector.
            return stream.TopicRequestAsync(Request.SubscriberHeartbeat, new BoolValue(),
                message => message.Unpack<Empty>(), token);
        }

        public async Task<TopicDelivery?> PeekAsync(int channel, TopicPosition position, CancellationToken token)
        {
            RequireFull();
            var item = await stream.TopicRequestAsync(Request.PeekAtPosition, Address(channel, position),
                message => message.Unpack<Wire.TopicElement>(), token).ConfigureAwait(false);
            if (item.Channel != channel || Position(item.Position) != position || item.Value.IsEmpty)
            {
                throw new InvalidDataException("Invalid peek response.");
            }
            return new TopicDelivery(channel, position, codec.Deserialize(PofBinary.Unwrap(item.Value.Span, out _)))
            {
                Timestamp = PublishedAt(item)
            };
        }

        public async Task<IReadOnlyList<TopicDelivery>> ReceiveFromChannelAsync(int channel, int limit, CancellationToken token)
        {
            var owner = CheckedOwner(channel);
            var call = new GrpcConnection.TopicCall(channel, owner);
            var request = new Wire.ReceiveRequest { Channel = channel, MaxMessages = limit };
            try
            {
                var response = await stream.TopicRequestAsync(Request.Receive, request,
                    message => message.Unpack<Wire.ReceiveResponse>(), token, call: call).ConfigureAwait(false);
                if (owner != call.AtReply?.Owner(channel))
                {
                    throw new InvalidOperationException("Channel ownership changed during receive.");
                }
                if (response.Status is not (Wire.ReceiveStatus.ReceiveSuccess or Wire.ReceiveStatus.ChannelExhausted)
                    || response.Values.Count > limit)
                {
                    throw new InvalidDataException($"Unexpected channel receive result: {response.Status}.");
                }
                ReadPosition(response.HeadPosition, boundary: true);
                var rows = new List<TopicDelivery>(response.Values.Count);
                foreach (var value in response.Values)
                {
                    var row = PagedTopicElement.Decode(value.Span, codec, call.AtReply!);
                    if (row.Channel != channel) throw new InvalidDataException("Unexpected delivery channel.");
                    rows.Add(row);
                }
                return rows;
            }
            catch (GrpcConnection.TopicOwnershipLostException)
            {
                throw new InvalidOperationException("Channel ownership changed before receive.");
            }
            catch (Exception error) when (call.Dispatched)
            {
                stream.RetireSubscriber(error);
                throw;
            }
        }

        public async Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken token)
        {
            var seek = new Wire.SeekRequest { ByPosition = new Wire.MapOfChannelAndPosition() };
            seek.ByPosition.Positions.Add(channel, Address(channel, position).Position);
            return await SeekAsync(channel, seek, token).ConfigureAwait(false)
                ?? throw new UncertainTopicOperationException("seek", new InvalidDataException("Missing gRPC seek position."));
        }

        public Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken token)
        {
            var seek = new Wire.SeekRequest { ByTimestamp = new Wire.MapOfChannelAndTimestamp() };
            seek.ByTimestamp.Timestamps.Add(channel, Timestamp.FromDateTimeOffset(timestamp));
            return SeekAsync(channel, seek, token);
        }

        private async Task<TopicPosition?> SeekAsync(int channel, Wire.SeekRequest seek, CancellationToken token)
        {
            var owner = CheckedOwner(channel);
            var call = new GrpcConnection.TopicCall(channel, owner);
            try
            {
                return await stream.TopicRequestAsync(Request.SeekSubscriber, seek, message =>
                {
                    var response = message.Unpack<Wire.SeekResponse>();
                    if (owner != call.AtReply?.Owner(channel))
                    {
                        throw new InvalidDataException("Channel ownership changed during seek.");
                    }
                    // A timestamp search on an empty channel can return no
                    // position. Position seeks must always confirm the channel.
                    if (seek.ByTimestamp != null && response.Positions.Count == 0) return null;
                    if (response.Positions.Count != 1 || !response.Positions.TryGetValue(channel, out var result))
                    {
                        throw new InvalidDataException("Seek did not confirm the requested channel.");
                    }
                    var head = ReadPosition(result.Head, boundary: true);
                    var actual = ReadPosition(result.SeekedTo, boundary: true);
                    // Java seeks to the predecessor of the first later element.
                    // Before page zero this has the same bits as NULL_POSITION.
                    if (actual == null && seek.ByTimestamp != null && head is { Page: 0, Offset: 0 })
                    {
                        return new TopicPosition(-1, int.MaxValue);
                    }
                    return actual ?? throw new InvalidDataException("Missing seek position.");
                }, token, "seek", call).ConfigureAwait(false);
            }
            catch (GrpcConnection.TopicOwnershipLostException)
            {
                throw new InvalidOperationException("Channel ownership changed before seek.");
            }
            catch (InvalidOperationException error) when (call.Dispatched)
            {
                // gRPC flattens a partial seek failure into a service error.
                // A failed reply cannot prove the group cursor stayed put.
                throw new UncertainTopicOperationException("seek", error);
            }
        }
    }
}
