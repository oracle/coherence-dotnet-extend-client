/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Runtime.CompilerServices;
using Oracle.Coherence.Client.Processing;

namespace Oracle.Coherence.Client.Query;

/// <summary>Bounded entry queries and server-side indexes on a typed cache.</summary>
public static class CacheQueryExtensions
{
    /// <summary>Return every matching entry or fail if more than <paramref name="maxResults"/> match.</summary>
    /// <remarks>The server is asked for at most one extra entry to detect overflow.</remarks>
    public static async Task<IReadOnlyList<KeyValuePair<TKey, TValue>>> QueryAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults,
        CancellationToken cancellationToken = default) where TKey : notnull =>
        await ReadAllAsync(cache, filter, maxResults, cancellationToken).ConfigureAwait(false);

    /// <summary>Read the complete bounded result and sort it locally using a .NET comparison.</summary>
    /// <remarks>Overflow fails before sorting. The comparison never executes on a server.</remarks>
    public static async Task<IReadOnlyList<KeyValuePair<TKey, TValue>>> QueryOrderedAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults,
        Comparison<KeyValuePair<TKey, TValue>> comparison, CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(comparison);
        var entries = await ReadAllAsync(cache, filter, maxResults, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        entries.Sort(comparison);
        cancellationToken.ThrowIfCancellationRequested();
        return entries;
    }

    private static async Task<List<KeyValuePair<TKey, TValue>>> ReadAllAsync<TKey, TValue>(
        INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults, CancellationToken token)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        ArgumentOutOfRangeException.ThrowIfEqual(maxResults, int.MaxValue);
        var transport = GetTransport(cache, token);
        var entries = await transport.QueryAsync<TKey, TValue>(filter.Definition, maxResults + 1, token)
            .ConfigureAwait(false);
        if (entries.Count > maxResults)
        {
            throw new InvalidOperationException(
                $"The query exceeded its limit of {maxResults} entries. Narrow the filter or increase the limit.");
        }
        return entries;
    }

    /// <summary>Read all cache entries in unordered pages using the server's continuation cookies.</summary>
    /// <param name="cache">The cache to scan.</param>
    /// <param name="pageSize">Maximum number of entries yielded to the caller at once.</param>
    /// <param name="maxTransferRows">Reject a server response above this row count. The server
    /// sets its own transfer size independently of the caller's page size.</param>
    /// <param name="cancellationToken">Stop enumeration and cancel any outstanding page request.</param>
    /// <remarks>Each enumeration owns its cursor. A disconnect fails the enumeration. This is
    /// a live scan, so concurrent changes can affect which mappings are observed.</remarks>
    public static async IAsyncEnumerable<IReadOnlyList<KeyValuePair<TKey, TValue>>> ScanPagesAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, int pageSize, int maxTransferRows = 65536,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTransferRows);
        ArgumentOutOfRangeException.ThrowIfEqual(maxTransferRows, int.MaxValue);
        var transport = GetTransport(cache, cancellationToken);
        var page = new List<KeyValuePair<TKey, TValue>>();
        await foreach (var batch in transport.ScanAsync<TKey, TValue>(maxTransferRows, cancellationToken)
                           .ConfigureAwait(false))
        {
            GetTransport(cache, cancellationToken);
            foreach (var entry in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                page.Add(entry);
                if (page.Count == pageSize)
                {
                    yield return page;
                    // Stop on cancellation, release or destruction before requesting more data.
                    GetTransport(cache, cancellationToken);
                    page = new();
                }
            }
        }
        if (page.Count != 0)
        {
            yield return page;
        }
    }

    /// <summary>Request an index shared by all users of the cache, optionally in natural order.</summary>
    public static Task AddIndexAsync<TKey, TValue, TProperty>(this INamedCache<TKey, TValue> cache,
        Extractor<TValue, TProperty> extractor, bool ordered = false, CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(extractor);
        return GetTransport(cache, cancellationToken).IndexAsync(extractor.Projection, true, ordered, cancellationToken);
    }

    /// <summary>Remove a cluster-wide index. Only the owner of an index should remove it.</summary>
    public static Task RemoveIndexAsync<TKey, TValue, TProperty>(this INamedCache<TKey, TValue> cache,
        Extractor<TValue, TProperty> extractor, CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(extractor);
        return GetTransport(cache, cancellationToken).IndexAsync(extractor.Projection, false, false, cancellationToken);
    }

    internal static IQueryTransport GetTransport<TKey, TValue>(INamedCache<TKey, TValue> cache,
        CancellationToken token) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        token.ThrowIfCancellationRequested();
        var transport = (cache as IQueryTarget)?.QueryTransport
            ?? throw new NotSupportedException("This cache does not support typed queries.");
        if (cache.IsDestroyed == true)
        {
            throw new InvalidOperationException("The cache was destroyed. Release this handle before reacquiring it.");
        }
        return transport;
    }
}

internal interface IQueryTarget
{
    IQueryTransport? QueryTransport { get; }
}

internal interface IQueryTransport
{
    // A connection can fail a pending read before its listener is notified.
    bool IsConnectionFailure(Exception error);
    Task<List<KeyValuePair<TKey, TValue>>> QueryAsync<TKey, TValue>(FilterDefinition filter,
        int limit, CancellationToken token) where TKey : notnull;
    IAsyncEnumerable<List<KeyValuePair<TKey, TValue>>> ScanAsync<TKey, TValue>(
        int maxTransferRows, CancellationToken token) where TKey : notnull;
    Task<object?> AggregateAsync(AggregateKind kind, FilterDefinition filter, CancellationToken token);
    Task IndexAsync(Projection projection, bool add, bool ordered, CancellationToken token);
}

/// <summary>Validate both transports' rows before exposing any results to the caller.</summary>
internal sealed class QueryRows<TKey, TValue>(int limit) where TKey : notnull
{
    private readonly HashSet<TKey> _keys = new();
    internal List<KeyValuePair<TKey, TValue>> Entries { get; } = new();

    internal void Add(object? key, object? value)
    {
        if (key is not TKey typedKey)
        {
            throw new InvalidCastException($"Expected a non-null query key of type {typeof(TKey)}.");
        }
        if (Entries.Count >= limit || !_keys.Add(typedKey))
        {
            throw new InvalidDataException("Unexpected extra or duplicate query entry.");
        }
        Entries.Add(new(typedKey, QueryResult.Read<TValue>(value)));
    }
}

internal static class QueryResult
{
    internal static T Read<T>(object? value)
    {
        if (value is T typed)
        {
            return typed;
        }
        if (value is null && default(T) is null)
        {
            return default!;
        }
        throw new InvalidCastException($"Expected {typeof(T)} but received {value?.GetType().FullName ?? "null"}.");
    }
}
