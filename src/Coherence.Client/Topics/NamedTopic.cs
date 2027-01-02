/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Topics;

/// <summary>A session-owned topic. Disposing it closes its local children and preserves the server topic.</summary>
public interface INamedTopic<T> : IAsyncDisposable
{
    /// <summary>The configured topic name.</summary>
    string Name { get; }

    /// <summary>True while this local handle is open and its topic binding has not failed or been retired.</summary>
    /// <remarks>This checks local state. It makes no remote readiness request.</remarks>
    bool IsActive { get; }

    /// <summary>Get the number of publication channels currently available.</summary>
    Task<int> GetChannelCountAsync(CancellationToken cancellationToken = default);

    /// <summary>List the current durable subscriber groups. The order is unspecified.</summary>
    Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken cancellationToken = default);

    /// <summary>Create a durable subscriber group if it does not exist. Messages can accumulate before a reader joins.</summary>
    Task EnsureSubscriberGroupAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Get the number of messages not yet committed by a named group across all channels.</summary>
    /// <remarks>After a rewind some servers can report a stale count. Check committed positions and delivery to confirm progress.</remarks>
    Task<long> GetRemainingMessagesAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Close local subscribers in this group and delete its progress for all clients.</summary>
    /// <remarks>Coordinate deletion with other group users. A new subscriber can create the group again.</remarks>
    Task DestroySubscriberGroupAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Close local children and destroy the topic and all groups for every client.</summary>
    /// <remarks>Coordinate recreation with other clients. Destruction targets a name on the server.</remarks>
    /// <exception cref="UncertainTopicOperationException">The server may have destroyed the topic. The handle is retired.</exception>
    Task DestroyAsync(CancellationToken cancellationToken = default);

    /// <summary>Create a publisher with ordered, single-value offers.</summary>
    Task<ITopicPublisher<T>> CreatePublisherAsync(CancellationToken cancellationToken = default);

    /// <summary>Join a durable named group using the simplified subscriber protocol and manual commits.</summary>
    Task<ITopicSubscriber<T>> CreateSubscriberAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Create an anonymous or named subscriber, optionally limited to specific channels.</summary>
    Task<ITopicSubscriber<T>> CreateSubscriberAsync(TopicSubscriberOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This topic does not support subscriber options.");
}

/// <summary>Select the server-managed reader or a client-directed channel reader.</summary>
public enum TopicSubscriberMode
{
    /// <summary>Let the proxy schedule delivery across channels.</summary>
    Simple,
    /// <summary>Initialize the full subscriber protocol and allow channel-specific reads.</summary>
    Full
}

/// <summary>Subscriber identity and requested channels. The client snapshots the settings when opening the subscriber.</summary>
public sealed class TopicSubscriberOptions
{
    /// <summary>The reader protocol. Existing applications use the simple protocol by default.</summary>
    public TopicSubscriberMode Mode { get; init; }

    /// <summary>A durable group name, or null for a private subscription that ends when closed.</summary>
    public string? Group { get; init; }

    /// <summary>Distinct zero-based channel numbers, or null for the default allocation across all channels.</summary>
    public IReadOnlyCollection<int>? Channels { get; init; }
}

/// <summary>An independently disposable publisher. Offers on this handle are serialized.</summary>
public interface ITopicPublisher<in T> : IAsyncDisposable
{
    /// <summary>Offer one non-null value on a zero-based channel and await the server's result.</summary>
    /// <exception cref="UncertainTopicOperationException">The offer may have been applied. Do not blindly retry.</exception>
    Task<TopicPublishResult> PublishAsync(T value, int channel = 0, CancellationToken cancellationToken = default);
}

/// <summary>A topic reader. Disposing a named subscriber preserves its group and committed progress.</summary>
public interface ITopicSubscriber<T> : IAsyncDisposable
{
    /// <summary>The durable subscriber group, or null for an anonymous reader.</summary>
    string? Group { get; }

    /// <summary>The subscriber protocol selected at open.</summary>
    TopicSubscriberMode Mode => TopicSubscriberMode.Simple;

    /// <summary>Read the seek boundaries before the first retained pages on the currently owned channels.</summary>
    Task<IReadOnlyDictionary<int, TopicPosition>> GetHeadsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Read the last published positions for the currently owned channels.</summary>
    Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Read committed positions for the currently owned channels. Channels without a position are omitted.</summary>
    Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Send a synchronous server heartbeat and await its acknowledgement.</summary>
    Task HeartbeatAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Inspect a position on an owned channel without advancing or committing the cursor.</summary>
    Task<TopicPeekResult<T>?> PeekAsync(int channel, TopicPosition position, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Check whether the current reader can seek on this channel. Ownership can change after the check.</summary>
    Task<bool> CanSeekAsync(int channel, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Check whether this full subscriber can seek by publication time on the given channel.</summary>
    /// <remarks>Ownership and provider capabilities can change after the check.</remarks>
    Task<bool> CanSeekByTimestampAsync(int channel, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Move the full subscriber to the element after the given position and return the server's seek position.</summary>
    /// <remarks>
    /// Check CanSeekAsync for this reader and channel. A successful seek invalidates earlier deliveries on
    /// this channel. Seeking backwards can roll back group progress but cannot restore discarded data.
    /// A failed verification of committed progress requires reopening the reader.
    /// </remarks>
    /// <exception cref="UncertainTopicOperationException">The server may have moved the cursor. Reopen and reconcile progress.</exception>
    Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Resume at the first retained element published strictly after the specified instant.</summary>
    /// <returns>The server's seek position, or null if the channel has no tail and the cursor was unchanged.</returns>
    /// <remarks>
    /// Uses server publication time. At or beyond the observed tail, the next publication remains eligible
    /// even if its timestamp is earlier than the requested time. Seeking invalidates previous deliveries on
    /// this channel and can rewind group progress. Concurrent expiry can prevent a seek.
    /// </remarks>
    /// <exception cref="UncertainTopicOperationException">The server may have moved the cursor. Reopen and reconcile progress.</exception>
    Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Receive up to the specified limit from one owned channel using the full protocol.</summary>
    Task<IReadOnlyList<TopicElement<T>>> ReceiveFromChannelAsync(int channel, int limit = 1,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Get the current channel allocation. Ownership can change before the next operation.</summary>
    Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This subscriber cannot query its channel allocation.");

    /// <summary>Receive up to the requested number of elements, or an empty list when none are available.</summary>
    /// <remarks>A full subscriber rotates across owned channels and returns the first nonempty batch.</remarks>
    /// <param name="limit">Maximum number of elements, from 1 to 65,536.</param>
    /// <param name="cancellationToken">Cancellation for this read only.</param>
    Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int limit = 1, CancellationToken cancellationToken = default);
}

/// <summary>One delivery from a channel, bound to the subscriber that received it.</summary>
public sealed class TopicElement<T>
{
    private readonly Func<CancellationToken, Task<TopicCommitResult>> _commit;

    private readonly Func<CancellationToken, Task<bool>> _isCommitted;

    internal TopicElement(T value, int channel, TopicPosition position,
        Func<CancellationToken, Task<TopicCommitResult>> commit, Func<CancellationToken, Task<bool>> isCommitted)
    {
        Value = value;
        Channel = channel;
        Position = position;
        _commit = commit;
        _isCommitted = isCommitted;
    }

    /// <summary>The received value.</summary>
    public T Value { get; }

    /// <summary>The zero-based publication channel.</summary>
    public int Channel { get; }

    /// <summary>The opaque position within this channel.</summary>
    public TopicPosition Position { get; }

    /// <summary>The server publication time in UTC, if supplied by the provider.</summary>
    public DateTimeOffset? Timestamp { get; internal init; }

    /// <summary>Ask the original subscriber whether this position is committed on its channel.</summary>
    public Task<bool> IsCommittedAsync(CancellationToken cancellationToken = default) =>
        _isCommitted(cancellationToken);

    /// <summary>Commit group progress through this delivery on its original subscriber and channel.</summary>
    /// <remarks>Closing the subscriber invalidates its deliveries. A later subscriber cannot commit them.</remarks>
    /// <exception cref="UncertainTopicOperationException">The commit may have been applied.</exception>
    public Task<TopicCommitResult> CommitAsync(CancellationToken cancellationToken = default) =>
        _commit(cancellationToken);
}
