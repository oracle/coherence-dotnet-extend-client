/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Topics;

// Optional session capability. An absent or rejected topic service never invalidates a cache.
internal interface ITopicSessionTransport
{
    Task<ITopicTransport> OpenTopicAsync(string name, CancellationToken token);
}

internal interface ITopicTransport : IAsyncDisposable
{
    bool IsActive { get; }
    Task<int> GetChannelCountAsync(CancellationToken token);
    Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token);
    Task EnsureSubscriberGroupAsync(string group, CancellationToken token);
    Task DestroySubscriberGroupAsync(string group, CancellationToken token);
    Task<long> GetRemainingMessagesAsync(string group, CancellationToken token);
    Task DestroyAsync(CancellationToken token);
    Task<IPublisherTransport> OpenPublisherAsync(CancellationToken token);
    Task<ISubscriberTransport> OpenSubscriberAsync(string? group, int[] channels, TopicSubscriberMode mode, CancellationToken token);
}

internal interface IPublisherTransport : IAsyncDisposable
{
    Task<TopicPublishResult> PublishAsync(int channel, object value, CancellationToken token);
}

// A closed group, malformed response or cancellation is not evidence of a lost connection.
internal interface ISubscriberConnection
{
    bool IsDisconnected { get; }
}

internal interface ISubscriberTransport : IAsyncDisposable, ISubscriberConnection
{
    Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken token);
    Task<IReadOnlyList<TopicDelivery>> ReceiveAsync(int limit, CancellationToken token);
    Task<IReadOnlyList<TopicDelivery>> ReceiveFromChannelAsync(int channel, int limit, CancellationToken token) =>
        throw new NotSupportedException();
    Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(int[] channels, CancellationToken token) =>
        throw new NotSupportedException();
    Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken token) =>
        throw new NotSupportedException();
    Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken token) =>
        throw new NotSupportedException();
    Task HeartbeatAsync(CancellationToken token) => throw new NotSupportedException();
    Task<TopicDelivery?> PeekAsync(int channel, TopicPosition position, CancellationToken token) =>
        throw new NotSupportedException();
    // Bind to the initialized reader. Simple protocol negotiation alone
    // cannot certify that queued messages become readable after a seek.
    bool SupportsSeek => false;
    bool SupportsTimestampSeek => false;
    Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken token) =>
        throw new NotSupportedException();
    Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken token) =>
        throw new NotSupportedException();
    Task<bool> IsCommittedAsync(TopicDelivery delivery, CancellationToken token);
    Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token);
}

// Capture the assignment when a reply arrives, before the next ownership event.
internal sealed record TopicDelivery(int Channel, TopicPosition Position, object? Value, TopicAssignment? Receipt = null)
{
    internal DateTimeOffset? Timestamp { get; init; }
}

// The first allocation may arrive after a receive. Keep identities for retained
// channels, never for channels that have left and rejoined the assignment.
internal sealed class TopicAssignment
{
    private readonly object _initial = new();
    private readonly Dictionary<int, object>? _owners;

    internal TopicAssignment() { }

    internal TopicAssignment(TopicAssignment previous, IEnumerable<int> channels)
    {
        _owners = new();
        foreach (int channel in channels)
        {
            if (channel < 0 || !_owners.TryAdd(channel, previous.Owner(channel) ?? new object()))
            {
                throw new InvalidDataException("Invalid subscriber channel allocation.");
            }
        }
    }

    internal object? Owner(int channel) => _owners == null ? _initial : _owners.GetValueOrDefault(channel);
}
