/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Topics;

/// <summary>An opaque position in one channel. Compare only within the same topic and channel.</summary>
public sealed record TopicPosition
{
    internal TopicPosition(long page, int offset) => (Page, Offset) = (page, offset);

    internal long Page { get; }
    internal int Offset { get; }
}

/// <summary>A value observed without taking delivery. A peek cannot be committed.</summary>
/// <param name="Value">The value read without advancing the cursor.</param>
/// <param name="Channel">The zero-based channel containing the value.</param>
/// <param name="Position">The element position inspected on the channel.</param>
public sealed record TopicPeekResult<T>(T Value, int Channel, TopicPosition Position)
{
    /// <summary>The server publication time in UTC, if supplied by the provider.</summary>
    public DateTimeOffset? Timestamp { get; internal init; }
}

/// <summary>The result of offering one value to a channel.</summary>
public enum TopicPublishStatus
{
    /// <summary>The server accepted the value.</summary>
    Published,
    /// <summary>The server declined the value because the topic was full.</summary>
    Full
}

/// <summary>The outcome, channel and optional server position for one publication.</summary>
/// <param name="Status">Whether the server accepted the message.</param>
/// <param name="Channel">The channel selected for publication.</param>
/// <param name="Position">The position when supplied by the publisher.</param>
public sealed record TopicPublishResult(TopicPublishStatus Status, int Channel, TopicPosition? Position = null);

/// <summary>The server's outcome for a subscriber commit.</summary>
public enum TopicCommitStatus
{
    /// <summary>The commit advanced the group's position.</summary>
    Committed,
    /// <summary>The group had already committed through this position.</summary>
    AlreadyCommitted,
    /// <summary>The server rejected the commit.</summary>
    Rejected,
    /// <summary>The server accepted the commit without channel ownership.</summary>
    Unowned,
    /// <summary>The server reported no position to advance.</summary>
    NothingToCommit
}

/// <summary>The commit outcome and position, if supplied by the server.</summary>
/// <param name="Status">The commit status returned by the server.</param>
/// <param name="Position">The position reported by the server, if present.</param>
public sealed record TopicCommitResult(TopicCommitStatus Status, TopicPosition? Position = null);

/// <summary>A dispatched topic mutation lost its confirmation. Reconcile before retrying.</summary>
public sealed class UncertainTopicOperationException : Exception
{
    internal UncertainTopicOperationException(string operation, Exception cause)
        : base($"The server may have applied the topic operation '{operation}'.", cause) { }
}
