/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Runtime.CompilerServices;

namespace Oracle.Coherence.Client.Events;

/// <summary>How a mapping changed its membership in a local event filter.</summary>
public enum CacheEventTransitionKind
{
    /// <summary>Only the new mapping matches, including a matching insertion.</summary>
    Entered,
    /// <summary>Both the previous and the new mapping match.</summary>
    Within,
    /// <summary>Only the previous mapping matches, including a matching deletion.</summary>
    Left
}

/// <summary>A membership transition retaining the original cache event and both mapping values.</summary>
/// <param name="Change">The original change, including its insert, update or delete kind.</param>
/// <param name="Kind">The change in filter membership.</param>
public sealed record CacheEventTransition<TKey, TValue>(CacheEvent<TKey, TValue> Change,
    CacheEventTransitionKind Kind) where TKey : notnull
{
    /// <summary>Whether the previous mapping existed and matched the predicate.</summary>
    public bool OldMatches => Kind is CacheEventTransitionKind.Within or CacheEventTransitionKind.Left;

    /// <summary>Whether the new mapping exists and matches the predicate.</summary>
    public bool NewMatches => Kind is CacheEventTransitionKind.Within or CacheEventTransitionKind.Entered;
}

/// <summary>Local, ordered selections over a full typed event stream.</summary>
/// <remarks>
/// These operators use the reader's existing buffer and registration. All events count toward
/// the buffer limit, including excluded entries. Selection produces no initial or replayed events.
/// </remarks>
public static class CacheEventSelection
{
    /// <summary>Yield changes for one key using the supplied comparer or the default .NET equality comparer.</summary>
    /// <remarks>Use stable keys and equality consistent with the cache's serialized keys.</remarks>
    public static IAsyncEnumerable<CacheEvent<TKey, TValue>> ForKey<TKey, TValue>(
        this IAsyncEnumerable<CacheEvent<TKey, TValue>> source, TKey key,
        IEqualityComparer<TKey>? comparer = null) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        comparer ??= EqualityComparer<TKey>.Default;
        return Read();

        async IAsyncEnumerable<CacheEvent<TKey, TValue>> Read(
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var change in source.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (comparer.Equals(change.Key, key))
                {
                    yield return change;
                }
            }
        }
    }

    /// <summary>Yield changes where the previous mapping, new mapping or both match a local predicate.</summary>
    /// <remarks>
    /// Evaluate the previous mapping first. Missing mappings never match and skip the predicate.
    /// Stored nulls and default values are passed through. The predicate runs as the caller reads
    /// the stream. A predicate exception ends this enumeration and propagates to the caller.
    /// </remarks>
    public static IAsyncEnumerable<CacheEventTransition<TKey, TValue>> SelectTransitions<TKey, TValue>(
        this IAsyncEnumerable<CacheEvent<TKey, TValue>> source, Func<TKey, TValue?, bool> predicate)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return Read();

        async IAsyncEnumerable<CacheEventTransition<TKey, TValue>> Read(
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var change in source.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                bool before = change.OldValue.Found && predicate(change.Key, change.OldValue.Value);
                bool after = change.NewValue.Found && predicate(change.Key, change.NewValue.Value);
                if (before || after)
                {
                    var kind = !before ? CacheEventTransitionKind.Entered
                        : after ? CacheEventTransitionKind.Within : CacheEventTransitionKind.Left;
                    yield return new(change, kind);
                }
            }
        }
    }
}
