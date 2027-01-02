/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

namespace Oracle.Coherence.Client.Topics;

/// <summary>A named reader that can rejoin its group after a transport disconnect.</summary>
public interface IRecoveringTopicSubscriber<T> : ITopicSubscriber<T>
{
    /// <summary>The number of successful replacements since the initial subscription.</summary>
    int RecoveryCount { get; }
}

/// <summary>Opt-in recovery for durable topic subscriptions.</summary>
public static class TopicSubscriptions
{
    /// <summary>Open a named subscriber and allow a bounded number of reconnect attempts on receive.</summary>
    public static Task<IRecoveringTopicSubscriber<T>> OpenRecoveringSubscriberAsync<T>(
        this ICoherenceSession session, string topicName, string group, int maxRecoveries,
        CancellationToken cancellationToken = default) =>
        session.OpenRecoveringSubscriberAsync<T>(topicName, new TopicSubscriberOptions { Group = group },
            maxRecoveries, cancellationToken);

    /// <summary>Open a durable reader with optional channel selection and a lifetime budget for reconnects.</summary>
    /// <remarks>
    /// Only a receive can initiate recovery, and only after a confirmed connection failure.
    /// Uncommitted elements can be redelivered. Old deliveries remain bound to their original reader.
    /// Opening a replacement consumes one attempt even if it fails. A missing group stops recovery.
    /// Coordinate group deletion and recreation externally. Checking the group and joining it are separate requests.
    /// Disposing this reader leaves the session and its shared topic open.
    /// </remarks>
    public static async Task<IRecoveringTopicSubscriber<T>> OpenRecoveringSubscriberAsync<T>(
        this ICoherenceSession session, string topicName, TopicSubscriberOptions options, int maxRecoveries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Group);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecoveries);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = new TopicSubscriberOptions { Group = options.Group, Channels = options.Channels?.ToArray(), Mode = options.Mode };
        var topic = await session.GetTopicAsync<T>(topicName, cancellationToken).ConfigureAwait(false);
        var reader = await topic.CreateSubscriberAsync(settings, cancellationToken).ConfigureAwait(false);
        if (reader is not ISubscriberConnection)
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw new NotSupportedException("This provider cannot distinguish a disconnect from subscriber retirement.");
        }
        return new RecoveringSubscriber<T>(session, topicName, settings, maxRecoveries, reader);
    }

    private sealed class RecoveringSubscriber<T>(ICoherenceSession session, string name, TopicSubscriberOptions options,
        int maxRecoveries, ITopicSubscriber<T> initial) : TopicResource(), IRecoveringTopicSubscriber<T>
    {
        private ITopicSubscriber<T> _current = initial;
        private int _remaining = maxRecoveries;
        private int _recovered;
        private bool _needsReader;

        public string Group => options.Group!;
        public TopicSubscriberMode Mode => options.Mode;
        public int RecoveryCount => Volatile.Read(ref _recovered);

        public Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.GetOwnedChannelsAsync(ct), cancellationToken);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.GetHeadsAsync(ct), cancellationToken);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.GetTailsAsync(ct), cancellationToken);

        public Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.GetLastCommittedAsync(ct), cancellationToken);

        public Task HeartbeatAsync(CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.HeartbeatAsync(ct), cancellationToken);

        public Task<TopicPeekResult<T>?> PeekAsync(int channel, TopicPosition position,
            CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.PeekAsync(channel, position, ct), cancellationToken);

        public Task<bool> CanSeekAsync(int channel, CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.CanSeekAsync(channel, ct), cancellationToken);

        public Task<bool> CanSeekByTimestampAsync(int channel, CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.CanSeekByTimestampAsync(channel, ct), cancellationToken);

        public Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.SeekAsync(channel, timestamp, ct), cancellationToken);

        public Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken cancellationToken = default) =>
            RunAsync(ct => _current.SeekAsync(channel, position, ct), cancellationToken);

        public Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int limit = 1, CancellationToken cancellationToken = default) =>
            ReceiveAsync(null, limit, cancellationToken);

        public Task<IReadOnlyList<TopicElement<T>>> ReceiveFromChannelAsync(int channel, int limit = 1,
            CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            return ReceiveAsync(channel, limit, cancellationToken);
        }

        private Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int? channel, int limit, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 65_536);
            return RunAsync(async ct =>
            {
                Exception? loss = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_needsReader || _current is ISubscriberConnection { IsDisconnected: true })
                    {
                        await RejoinAsync(loss, ct).ConfigureAwait(false);
                    }
                    try
                    {
                        return channel.HasValue
                            ? await _current.ReceiveFromChannelAsync(channel.Value, limit, ct).ConfigureAwait(false)
                            : await _current.ReceiveAsync(limit, ct).ConfigureAwait(false);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested &&
                        error is not (InvalidDataException or InvalidCastException or UncertainTopicOperationException) &&
                        _current is ISubscriberConnection { IsDisconnected: true })
                    {
                        _needsReader = true;
                        loss = error;
                    }
                }
            }, cancellationToken);
        }

        private async Task RejoinAsync(Exception? loss, CancellationToken token)
        {
            if (_remaining == 0)
            {
                throw new IOException("The topic subscriber recovery budget is exhausted.", loss);
            }
            --_remaining;
            _needsReader = true;
            await _current.DisposeAsync().ConfigureAwait(false);
            var topic = await session.GetTopicAsync<T>(name, token).ConfigureAwait(false);
            var groups = await topic.GetSubscriberGroupsAsync(token).ConfigureAwait(false);
            if (!groups.Contains(Group, StringComparer.Ordinal))
            {
                _remaining = 0;
                throw new InvalidOperationException("The durable group no longer exists.", loss);
            }
            _current = await CheckOpenAsync(topic.CreateSubscriberAsync(options, token), token).ConfigureAwait(false);
            _needsReader = false;
            Interlocked.Increment(ref _recovered);
        }

        protected override ValueTask CloseCoreAsync() => _current.DisposeAsync();
    }
}
