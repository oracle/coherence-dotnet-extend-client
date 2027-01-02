/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

namespace Oracle.Coherence.Client.Topics;

internal sealed partial class NamedTopic<T>
{
    private sealed class Subscriber(NamedTopic<T> owner, string? group, int[] channels, TopicSubscriberMode mode,
        ISubscriberTransport transport, Action<TopicResource> release)
        : Child(owner, transport, release), ITopicSubscriber<T>, ISubscriberConnection
    {
        private readonly Dictionary<int, long> _seeks = new();
        private int _nextChannel;
        private volatile bool _invalidCursor;
        public string? Group => group;
        public TopicSubscriberMode Mode => mode;
        public bool IsDisconnected => !_invalidCursor && transport.IsDisconnected;

        private bool Allows(int channel) =>
            channel >= 0 && (channels.Length == 0 || Array.BinarySearch(channels, channel) >= 0);

        public Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken cancellationToken = default) =>
            RunAsync(OwnedAsync, cancellationToken);

        private async Task<IReadOnlyList<int>> OwnedAsync(CancellationToken token)
        {
            var owned = await transport.GetOwnedChannelsAsync(token).ConfigureAwait(false);
            if (owned.Any(channel => !Allows(channel)) || owned.Distinct().Count() != owned.Count)
            {
                throw new InvalidDataException("Invalid subscriber channel assignment.");
            }
            return owned;
        }

        private async Task CheckOwnerAsync(int channel, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            if (!Allows(channel) || !(await OwnedAsync(token).ConfigureAwait(false)).Contains(channel))
            {
                throw new InvalidOperationException("The subscriber does not own this channel.");
            }
        }

        private void RequireFull()
        {
            if (mode != TopicSubscriberMode.Full) throw new NotSupportedException("This control requires a full subscriber.");
        }

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(CancellationToken cancellationToken = default) =>
            PositionsAsync(transport.GetHeadsAsync, cancellationToken);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken cancellationToken = default) =>
            PositionsAsync((_, ct) => transport.GetTailsAsync(ct), cancellationToken);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken cancellationToken = default) =>
            PositionsAsync((_, ct) => transport.GetLastCommittedAsync(ct), cancellationToken);

        private Task<IReadOnlyDictionary<int, TopicPosition>> PositionsAsync(
            Func<int[], CancellationToken, Task<IReadOnlyDictionary<int, TopicPosition>>> fetch,
            CancellationToken token) =>
            RunAsync<IReadOnlyDictionary<int, TopicPosition>>(async ct =>
            {
                RequireFull();
                int[] owned = (await OwnedAsync(ct).ConfigureAwait(false)).ToArray();
                var result = new Dictionary<int, TopicPosition>();
                if (owned.Length == 0) return result;
                var positions = await fetch(owned, ct).ConfigureAwait(false);
                foreach (int channel in owned)
                {
                    if (positions.TryGetValue(channel, out var position)) result.Add(channel, position);
                }
                return result;
            }, token);

        public Task HeartbeatAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct =>
            {
                RequireFull();
                return transport.HeartbeatAsync(ct);
            }, cancellationToken);

        public Task<TopicPeekResult<T>?> PeekAsync(int channel, TopicPosition position,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(position);
            if (position.Offset < 0) throw new ArgumentException("Specify an element position.", nameof(position));
            return RunAsync<TopicPeekResult<T>?>(async ct =>
            {
                RequireFull();
                await CheckOwnerAsync(channel, ct).ConfigureAwait(false);
                var row = await transport.PeekAsync(channel, position, ct).ConfigureAwait(false);
                if (row == null) return null;
                if (row.Channel != channel || row.Position != position)
                {
                    throw new InvalidDataException("The server returned a different topic position.");
                }
                return new TopicPeekResult<T>(ReadValue(row), channel, position) { Timestamp = row.Timestamp };
            }, cancellationToken);
        }

        public Task<bool> CanSeekAsync(int channel, CancellationToken cancellationToken = default) =>
            CanSeekAsync(channel, false, cancellationToken);

        public Task<bool> CanSeekByTimestampAsync(int channel, CancellationToken cancellationToken = default) =>
            CanSeekAsync(channel, true, cancellationToken);

        private bool SupportsSeek(bool byTime) =>
            mode == TopicSubscriberMode.Full && transport.SupportsSeek && (!byTime || transport.SupportsTimestampSeek);

        private Task<bool> CanSeekAsync(int channel, bool byTime, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            return RunAsync(async ct => !_invalidCursor && SupportsSeek(byTime) && Allows(channel) &&
                (await OwnedAsync(ct).ConfigureAwait(false)).Contains(channel), token);
        }

        public Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(position);
            return RunAsync(async ct =>
            {
                await CheckSeekAsync(channel, false, ct).ConfigureAwait(false);
                return await SeekAndVerifyAsync(channel, () => transport.SeekAsync(channel, position, ct), ct)
                    .ConfigureAwait(false);
            }, cancellationToken);
        }

        public Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            RunAsync<TopicPosition?>(async ct =>
            {
                await CheckSeekAsync(channel, true, ct).ConfigureAwait(false);
                // Older proxies try to seek to a null position when nothing is strictly later.
                // Resolve that case before dispatch. A racing append must remain readable.
                var tails = await transport.GetTailsAsync(ct).ConfigureAwait(false);
                if (!tails.TryGetValue(channel, out var tail)) return null;
                var row = await transport.PeekAsync(channel, tail, ct).ConfigureAwait(false);
                if (row?.Timestamp is not { } published || row.Channel != channel || row.Position != tail)
                {
                    throw new InvalidDataException("Could not verify the publication time at the channel tail.");
                }
                return await SeekAndVerifyAsync(channel, () => SeekByTimeAsync(channel, timestamp, tail, published, ct), ct)
                    .ConfigureAwait(false);
            }, cancellationToken);

        private async Task<TopicPosition> SeekByTimeAsync(int channel, DateTimeOffset timestamp, TopicPosition tail,
            DateTimeOffset published, CancellationToken token)
        {
            bool atTail = timestamp >= published;
            var result = atTail
                ? await transport.SeekAsync(channel, tail, token).ConfigureAwait(false)
                : await transport.SeekAsync(channel, timestamp, token).ConfigureAwait(false);
            if (result == null || atTail && result != tail)
            {
                throw new UncertainTopicOperationException("seek",
                    new InvalidDataException("The server did not confirm the requested seek."));
            }
            return result;
        }

        private Task CheckSeekAsync(int channel, bool byTime, CancellationToken token)
        {
            CheckCursor();
            if (!SupportsSeek(byTime))
            {
                throw new NotSupportedException("Seek requires a verified full subscriber binding.");
            }
            return CheckOwnerAsync(channel, token);
        }

        private async Task<TopicPosition> SeekAndVerifyAsync(int channel, Func<Task<TopicPosition>> dispatch,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await dispatch().ConfigureAwait(false);
                await VerifySeekAsync(channel, result, token).ConfigureAwait(false);
                _seeks[channel] = _seeks.GetValueOrDefault(channel) + 1;
                return result;
            }
            catch (UncertainTopicOperationException)
            {
                // A later commit must not cross a cursor change we cannot confirm.
                _invalidCursor = true;
                throw;
            }
        }

        private async Task VerifySeekAsync(int channel, TopicPosition actual, CancellationToken token)
        {
            // Some servers acknowledge a rewind to just before a committed
            // value but leave that commit in place. The next poll would skip it.
            try
            {
                var progress = await transport.GetLastCommittedAsync(token).ConfigureAwait(false);
                if (progress.TryGetValue(channel, out var committed) &&
                    (committed.Page > actual.Page || committed.Page == actual.Page && committed.Offset > actual.Offset))
                {
                    throw new InvalidDataException("Committed progress is ahead of the acknowledged seek position.");
                }
            }
            catch (Exception error)
            {
                // The seek was already dispatched. Never repeat it on a failed readback.
                throw new UncertainTopicOperationException("seek", error);
            }
        }

        private void CheckCursor()
        {
            if (_invalidCursor)
            {
                throw new InvalidOperationException("The cursor is no longer reliable. Dispose and reopen the subscriber.");
            }
        }

        private Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, long seek, CancellationToken token) =>
            RunAsync(ct =>
            {
                CheckCursor();
                return seek == _seeks.GetValueOrDefault(delivery.Channel)
                    ? transport.CommitAsync(delivery, ct)
                    : Task.FromResult(new TopicCommitResult(TopicCommitStatus.Rejected));
            }, token);

        public Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int limit = 1, CancellationToken cancellationToken = default) =>
            ReceiveAsync(null, limit, cancellationToken);

        public Task<IReadOnlyList<TopicElement<T>>> ReceiveFromChannelAsync(int channel, int limit = 1,
            CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            return ReceiveAsync(channel, limit, cancellationToken);
        }

        private Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int? channel, int limit, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 65_536);
            return RunAsync<IReadOnlyList<TopicElement<T>>>(async ct =>
            {
                CheckCursor();
                var rows = await ReadAsync(channel, limit, ct).ConfigureAwait(false);
                if (rows.Count > limit)
                {
                    _invalidCursor = true;
                    throw new InvalidDataException("The server exceeded the requested delivery count.");
                }
                var result = new TopicElement<T>[rows.Count];
                for (int i = 0; i < rows.Count; ++i)
                {
                    var row = rows[i];
                    if (!Allows(row.Channel))
                    {
                        _invalidCursor = true;
                        throw new InvalidDataException("The server delivered an unrequested channel.");
                    }
                    // A later commit must not skip a delivery we failed to convert.
                    if (row.Value is not T) _invalidCursor = true;
                    long seek = _seeks.GetValueOrDefault(row.Channel);
                    result[i] = new TopicElement<T>(ReadValue(row), row.Channel, row.Position,
                        t => CommitAsync(row, seek, t),
                        t => RunAsync(inner => transport.IsCommittedAsync(row, inner), t)) { Timestamp = row.Timestamp };
                }
                return result;
            }, token);
        }

        private static T ReadValue(TopicDelivery row) => row.Value is T value
            ? value : throw new InvalidCastException($"The delivered value is not a non-null {typeof(T)}.");

        private async Task<IReadOnlyList<TopicDelivery>> ReadAsync(int? channel, int limit, CancellationToken token)
        {
            if (mode == TopicSubscriberMode.Simple)
            {
                if (channel.HasValue) throw new NotSupportedException("Channel reads require a full subscriber.");
                return await transport.ReceiveAsync(limit, token).ConfigureAwait(false);
            }
            if (channel.HasValue)
            {
                await CheckOwnerAsync(channel.Value, token).ConfigureAwait(false);
                return await PollAsync(channel.Value, limit, token).ConfigureAwait(false);
            }

            // Don't risk losing deliveries from an earlier successful poll if
            // a later channel times out. Return the first non-empty batch.
            var owned = await OwnedAsync(token).ConfigureAwait(false);
            for (int i = 0; i < owned.Count; i++)
            {
                _nextChannel %= owned.Count;
                int current = owned[_nextChannel++];
                var rows = await PollAsync(current, limit, token).ConfigureAwait(false);
                if (rows.Count > 0) return rows;
            }
            return [];
        }

        private async Task<IReadOnlyList<TopicDelivery>> PollAsync(int channel, int limit, CancellationToken token)
        {
            var rows = await transport.ReceiveFromChannelAsync(channel, limit, token).ConfigureAwait(false);
            if (rows.Any(row => row.Channel != channel))
            {
                _invalidCursor = true;
                throw new InvalidDataException("The server returned another channel's deliveries.");
            }
            return rows;
        }
    }
}
