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

/// <summary>Subscriber identity and requested channels. The client snapshots the settings when opening the subscriber.</summary>
public sealed class TopicSubscriberOptions
{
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

    /// <summary>Get the current channel allocation. Ownership can change before the next operation.</summary>
    Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This subscriber cannot query its channel allocation.");

    /// <summary>Receive up to the requested number of elements, or an empty list when none are available.</summary>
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

    /// <summary>Ask the original subscriber whether this position is committed on its channel.</summary>
    public Task<bool> IsCommittedAsync(CancellationToken cancellationToken = default) =>
        _isCommitted(cancellationToken);

    /// <summary>Commit group progress through this delivery on its original subscriber and channel.</summary>
    /// <remarks>Closing the subscriber invalidates its deliveries. A later subscriber cannot commit them.</remarks>
    /// <exception cref="UncertainTopicOperationException">The commit may have been applied.</exception>
    public Task<TopicCommitResult> CommitAsync(CancellationToken cancellationToken = default) =>
        _commit(cancellationToken);
}
