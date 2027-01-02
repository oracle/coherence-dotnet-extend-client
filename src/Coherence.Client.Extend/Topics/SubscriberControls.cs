/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Topics;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendTopic
{
    internal sealed partial class Subscriber
    {
        private TopicAssignment? _ownership;
        private bool _initialized;

        // Simple and full subscribers share the same v1 protocols. Only the
        // initialized full binding can poll a specific channel after a seek.
        public bool SupportsSeek => mode == TopicSubscriberMode.Full && _initialized && receiver.IsActive;

        internal async Task InitializeAsync(bool anonymous, CancellationToken token)
        {
            receiver.CheckOpen();
            // An initial bind omits all three optional reconnect flags.
            var subscription = await TopicRequest.SendAsync(channel, TopicRequest.InitializeSubscription, null, r =>
            {
                if (r.Result is not object[] response ||
                    response is not [long id, long timestamp, object[] { Length: > 0 } heads] ||
                    (anonymous ? id != 0 || timestamp != 0 : id <= 0 || timestamp <= 0) ||
                    heads.Any(p => p is not TopicPosition position || !IsBoundary(position) && !IsUnset(position)))
                {
                    throw new InvalidDataException("Invalid Extend subscription initialization.");
                }
                return id;
            }, token).ConfigureAwait(false);

            // Anonymous subscriptions have no durable ID. Asking Java to
            // ensure subscription zero is invalid and can break that reader.
            if (!anonymous)
            {
                bool ensured = await TopicRequest.SendAsync(channel, TopicRequest.EnsureSubscription,
                    w => w.WriteInt64(11, subscription),
                    r => r.Result is bool ok ? ok : throw new InvalidDataException("Invalid subscription confirmation."),
                    token).ConfigureAwait(false);
                if (!ensured)
                {
                    throw new InvalidOperationException("The Extend subscription is no longer available.");
                }
            }
            receiver.CheckOpen();
            _initialized = true;
        }

        public Task HeartbeatAsync(CancellationToken token)
        {
            receiver.CheckOpen();
            // The omitted asynchronous flag requests an acknowledged heartbeat.
            return TopicRequest.SendAsync(channel, TopicRequest.Heartbeat, null,
                r => r.Result is null ? true : throw new InvalidDataException("Unexpected heartbeat response."), token);
        }

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken token) =>
            PositionsAsync(TopicRequest.GetLastCommitted, null, token);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken token) =>
            PositionsAsync(TopicRequest.GetTails, null, token);

        public async Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(int[] channels,
            CancellationToken token)
        {
            // Java requires an explicit channel array and dereferences the
            // first page of every requested channel. Skip unpopulated ones.
            var tails = await GetTailsAsync(token).ConfigureAwait(false);
            int[] active = channels.Length == 0 ? tails.Keys.ToArray() : channels.Where(tails.ContainsKey).ToArray();
            return active.Length == 0
                ? new Dictionary<int, TopicPosition>()
                : await PositionsAsync(TopicRequest.GetHeads, active, token).ConfigureAwait(false);
        }

        private Task<IReadOnlyDictionary<int, TopicPosition>> PositionsAsync(int request, int[]? channels,
            CancellationToken token)
        {
            receiver.CheckOpen();
            return TopicRequest.SendAsync<IReadOnlyDictionary<int, TopicPosition>>(channel, request,
                channels == null ? null : w => w.WriteInt32Array(10, channels), r =>
                {
                    if (r.Result is not IDictionary positions)
                    {
                        throw new InvalidDataException("Invalid Extend topic position map.");
                    }
                    var result = new Dictionary<int, TopicPosition>(positions.Count);
                    foreach (DictionaryEntry row in positions)
                    {
                        if (row.Key is not int index || index < 0 ||
                            channels != null && !channels.Contains(index) || row.Value is not TopicPosition position)
                        {
                            throw new InvalidDataException("Invalid Extend topic position entry.");
                        }
                        // Polling an empty channel can create its first page
                        // with a tail of -1. There is still no element to peek.
                        if (IsUnset(position) || request == TopicRequest.GetTails &&
                            position is { Page: >= 0, Offset: -1 })
                        {
                            continue;
                        }
                        if (!IsBoundary(position) || position.Offset == -1 && request != TopicRequest.GetHeads)
                        {
                            throw new InvalidDataException("Invalid Extend topic position.");
                        }
                        result.Add(index, position);
                    }
                    return result;
                }, token);
        }

        private static bool IsBoundary(TopicPosition position) => position.Page >= 0 && position.Offset >= -1;

        private static bool IsUnset(TopicPosition position) =>
            position is { Page: -1, Offset: -1 or int.MaxValue };

        public Task<TopicDelivery?> PeekAsync(int index, TopicPosition position, CancellationToken token)
        {
            receiver.CheckOpen();
            return TopicRequest.SendAsync<TopicDelivery?>(channel, TopicRequest.Peek, w =>
            {
                w.WriteInt32(10, index);
                w.WriteObject(11, position);
            }, r =>
            {
                if (r.Result == null)
                {
                    return null;
                }
                if (r.Result is not TopicWire.PageElement { Binary: not null } element || r.Assignment == null)
                {
                    throw new InvalidDataException("Invalid Extend topic peek response.");
                }
                var row = TopicWire.Decode(element.Binary, channel.Serializer, r.Assignment);
                if (row.Channel != index || row.Position != position)
                {
                    throw new InvalidDataException("The proxy returned a different topic element.");
                }
                // A peek is not a delivery and cannot authorize a commit.
                return row with { Receipt = null };
            }, token);
        }

        public Task<IReadOnlyList<TopicDelivery>> ReceiveFromChannelAsync(int index, int limit, CancellationToken token)
        {
            receiver.CheckOpen();
            if (mode != TopicSubscriberMode.Full || !_initialized)
            {
                throw new NotSupportedException("Channel receive requires a full Extend subscriber.");
            }
            var owner = RequireOwner(index);
            return TopicRequest.SendAsync<IReadOnlyList<TopicDelivery>>(channel, TopicRequest.Receive, w =>
            {
                w.WriteInt32(10, index);
                w.WriteInt32(11, limit);
            }, r =>
            {
                // PollProcessor may return the last values of a sealed page
                // with Exhausted. They are still deliveries for this owner.
                if (r.Result is not TopicWire.Received { Elements: not null, Status: "Success" or "Exhausted" } result ||
                    r.Assignment?.Owner(index) != owner || result.Elements.Count > limit)
                {
                    throw new InvalidDataException("Invalid Extend channel receive result.");
                }
                var rows = new List<TopicDelivery>(result.Elements.Count);
                foreach (var element in result.Elements)
                {
                    var row = TopicWire.Decode(element, channel.Serializer, r.Assignment);
                    if (row.Channel != index)
                    {
                        throw new InvalidDataException("A channel receive returned a different channel.");
                    }
                    rows.Add(row);
                }
                return rows;
            }, token);
        }

        private object RequireOwner(int index)
        {
            var owner = _ownership?.Owner(index);
            return owner != null && owner == receiver.Current.Owner(index)
                ? owner : throw new InvalidOperationException("Subscriber channel ownership changed before dispatch.");
        }

        public bool SupportsTimestampSeek => SupportsSeek;

        public Task<TopicPosition?> SeekAsync(int index, DateTimeOffset timestamp, CancellationToken token) =>
            SendSeekAsync(index, TopicWire.Instant.From(timestamp), token);

        public async Task<TopicPosition> SeekAsync(int index, TopicPosition position, CancellationToken token) =>
            await SendSeekAsync(index, position, token).ConfigureAwait(false)
            ?? throw new UncertainTopicOperationException("seek", new InvalidDataException("Missing Extend seek position."));

        private Task<TopicPosition?> SendSeekAsync(int index, object target, CancellationToken token)
        {
            receiver.CheckOpen();
            bool byTime = target is TopicWire.Instant;
            if (!(byTime ? SupportsTimestampSeek : SupportsSeek))
            {
                throw new NotSupportedException("Seek requires a full Extend subscriber.");
            }
            var owner = RequireOwner(index);
            return TopicRequest.SendAsync<TopicPosition?>(channel, TopicRequest.Seek, w =>
            {
                var targets = new Hashtable { [index] = target };
                if (byTime)
                {
                    w.WriteDictionary(12, targets, typeof(int), typeof(TopicWire.Instant));
                }
                else
                {
                    w.WriteDictionary(11, targets);
                }
            }, r => ReadSeekResult(r, index, owner, byTime), token, "seek");
        }

        private static TopicPosition? ReadSeekResult(TopicReply reply, int index, object owner, bool byTime)
        {
            if (reply.Assignment?.Owner(index) != owner || reply.Result is not IDictionary map)
            {
                throw new InvalidDataException("Unconfirmed Extend seek position or channel ownership.");
            }
            if (byTime && map.Count == 0) return null;
            if (map.Count != 1 ||
                map[index] is not TopicWire.SeekResult { Head: { } head, Position: { } actual } || !IsBoundary(head))
            {
                throw new InvalidDataException("Invalid Extend seek result.");
            }
            // A timestamp match at the start of page zero has a negative predecessor.
            bool beforeFirst = byTime && head is { Page: 0, Offset: 0 } && actual is { Page: -1, Offset: int.MaxValue };
            if (!IsBoundary(actual) && !beforeFirst)
            {
                throw new InvalidDataException("Invalid Extend seek position.");
            }
            return actual;
        }
    }
}
