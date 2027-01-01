/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Query;

namespace Oracle.Coherence.Client.Processing;

/// <summary>One-shot aggregations performed by storage members.</summary>
public static class Aggregations
{
    /// <summary>Count matching entries, including stored nulls.</summary>
    public static Aggregation<int> Count() => new(AggregateKind.Count);

    /// <summary>Sum matching numeric values as 64-bit integers. A selection with no numbers returns null.</summary>
    public static Aggregation<long?> LongSum() => new(AggregateKind.LongSum);
}

/// <summary>A reusable aggregation definition without a cluster-wide registration.</summary>
public sealed class Aggregation<TResult>
{
    internal Aggregation(AggregateKind kind) => Kind = kind;
    internal AggregateKind Kind { get; }
}

/// <summary>On-demand aggregation of cache entries.</summary>
public static class CacheAggregationExtensions
{
    /// <summary>Aggregate matching entries once. Omitting the filter selects all entries.</summary>
    public static async Task<TResult> AggregateAsync<TKey, TValue, TResult>(this INamedCache<TKey, TValue> cache,
        Aggregation<TResult> definition, Filter<TValue>? filter = null, CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(definition);
        var transport = CacheQueryExtensions.GetTransport(cache, cancellationToken);
        var result = await transport.AggregateAsync(definition.Kind, filter?.Definition ?? FilterDefinition.All,
            cancellationToken).ConfigureAwait(false);
        return QueryResult.Read<TResult>(result);
    }
}
