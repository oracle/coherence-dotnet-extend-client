/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Runtime.CompilerServices;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Query;

namespace Oracle.Coherence.Client.Views;

/// <summary>Observe complete, bounded server query results on a typed cache.</summary>
public static class QueryViews
{
    /// <summary>Subscribe before the first query and refresh the result when entries change.</summary>
    /// <remarks>
    /// Each enumeration owns one subscription. The server evaluates the filter. An optional
    /// comparison sorts a complete result locally. Every cache event invalidates the result,
    /// including changes that do not affect membership. Changes may coalesce and consecutive
    /// snapshots may be equal. Continuous writes can delay publication.
    /// A listener gap terminates the enumeration. Enumerate again to rebuild on a new registration.
    /// A snapshot is not transactional and can lag writes whose events have not arrived yet.
    /// </remarks>
    public static async IAsyncEnumerable<IReadOnlyList<KeyValuePair<TKey, TValue>>> WatchQueryAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults,
        Comparison<KeyValuePair<TKey, TValue>>? comparison = null, int eventCapacity = 256,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        ArgumentOutOfRangeException.ThrowIfEqual(maxResults, int.MaxValue);
        await using var subscription = await cache.SubscribeAsync(eventCapacity, cancellationToken).ConfigureAwait(false);
        await foreach (var rows in ObserveAsync(cache, filter, maxResults, comparison, subscription,
                           null, cancellationToken).ConfigureAwait(false))
        {
            yield return rows;
        }
    }

    /// <summary>Register a listener and load the first complete query result before returning.</summary>
    /// <remarks>
    /// The view refreshes in the background. After a listener gap it can resubscribe and rebuild
    /// up to <paramref name="maxRecoveries"/> times over its lifetime. A failed registration,
    /// failed query, destroyed cache or exhausted budget ends the view. Cancellation affects opening
    /// only. Dispose the view to stop it without releasing the cache.
    /// </remarks>
    public static async Task<RecoveringQueryView<TKey, TValue>> OpenRecoveringQueryAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults, int maxRecoveries,
        Comparison<KeyValuePair<TKey, TValue>>? comparison = null, int eventCapacity = 256,
        CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        ArgumentOutOfRangeException.ThrowIfEqual(maxResults, int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecoveries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventCapacity);
        cancellationToken.ThrowIfCancellationRequested();
        var view = new RecoveringQueryView<TKey, TValue>(cache, filter, maxResults, maxRecoveries,
            comparison, eventCapacity);
        try
        {
            await view.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return view;
        }
        catch
        {
            await view.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async IAsyncEnumerable<IReadOnlyList<KeyValuePair<TKey, TValue>>> ObserveAsync<TKey, TValue>(
        INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults,
        Comparison<KeyValuePair<TKey, TValue>>? comparison, CacheSubscription<TKey, TValue> subscription,
        Action? invalidate, [EnumeratorCancellation] CancellationToken cancellationToken) where TKey : notnull
    {
        var changes = subscription.Invalidations;
        while (changes != null && !subscription.Completion.IsCompleted)
        {
            // Revoke a maintained result before removing any pending invalidations.
            invalidate?.Invoke();
            // This private subscriber only needs an invalidation signal. Coalesce a burst
            // without decoding keys or values outside the query's result set.
            while (changes.TryRead(out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (subscription.Completion.IsCompleted)
            {
                break;
            }

            var rows = comparison == null
                ? await cache.QueryAsync(filter, maxResults, cancellationToken).ConfigureAwait(false)
                : await cache.QueryOrderedAsync(filter, maxResults, comparison, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (subscription.Completion.IsCompleted)
            {
                break;
            }
            // A response can arrive after changes to rows already read by the server.
            // Refresh again before publishing if we observed any such invalidation.
            if (changes.TryPeek(out _))
            {
                continue;
            }
            yield return rows;
            if (!await changes.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }
        await subscription.Completion.ConfigureAwait(false);
    }
}
