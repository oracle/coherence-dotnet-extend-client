/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Client;

namespace GrpcInterop;

/// <summary>Check bounded queries and one-shot aggregation against the same Java data on both providers.</summary>
internal static class CacheQueryInterop
{
    internal static async Task VerifyAsync(ICoherenceSession extend, ICoherenceSession grpc)
    {
        await PartitionQueries.VerifyAsync(extend, grpc);
        await PartitionQueries.VerifyAsync(grpc, extend);
        await QueryScan.VerifyAsync(grpc);
        await RegexQueryChecks.VerifyAsync(grpc);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string name = $"grpc-query-{Guid.NewGuid():N}";
        var first = await extend.GetCacheAsync<int, long?>(name, token);
        var second = await grpc.GetCacheAsync<int, long?>(name, token);
        var value = Extractors.Identity<long?>();
        var range = value.AtLeast(10).And(value.LessThan(20));
        var count = Aggregations.Count();
        var sum = Aggregations.LongSum();

        if (await second.AggregateAsync(count, range, token) != 0 ||
            await second.AggregateAsync(sum, range, token) != null ||
            (await second.QueryAsync(range, 1, token)).Count != 0)
        {
            throw new InvalidDataException("Expected an empty query, zero count and null sum.");
        }
        await first.PutAllAsync(Enumerable.Range(1, 30).ToDictionary(i => i, i => (long?)i), token);
        await first.PutAsync(0, null, token);
        await second.AddIndexAsync(value, ordered: true, cancellationToken: token);
        try
        {
            foreach (var cache in new[] { second, first })
            {
                await VerifySelectionAsync(cache, range, token);
                await VerifyPagesAsync(cache, range, token);
            }
            await second.PutAsync(10, 99, token);
            if (await first.AggregateAsync(sum, range, token) != 135L ||
                (await second.QueryAsync(range, 9, token)).Count != 9)
            {
                throw new InvalidDataException("A query used stale index or aggregate data.");
            }
        }
        finally
        {
            await second.RemoveIndexAsync(value, token);
            await first.ClearAsync(token);
        }
        Console.WriteLine("Verified cross-provider indexes, filters, bounded pages, sorting and one-shot aggregations.");
    }

    private static async Task VerifySelectionAsync(INamedCache<int, long?> cache,
        Filter<long?> range, CancellationToken token)
    {
        if (await cache.AggregateAsync(Aggregations.Count(), range, token) != 10 ||
            await cache.AggregateAsync(Aggregations.LongSum(), range, token) != 145L ||
            await cache.AggregateAsync(Aggregations.Count(), cancellationToken: token) != 31)
        {
            throw new InvalidDataException("Filtered aggregate disagreed with the Java data.");
        }
        var onlyNull = (await cache.QueryAsync(Extractors.Identity<long?>().EqualTo(null), 1, token)).Single();
        if (onlyNull.Key != 0 || onlyNull.Value != null)
        {
            throw new InvalidDataException("Lost a present null query result.");
        }
        var ordered = await cache.QueryOrderedAsync(range, 10, (x, y) => x.Key.CompareTo(y.Key), token);
        if (!ordered.Select(row => row.Key).SequenceEqual(Enumerable.Range(10, 10)) ||
            ordered.Any(row => row.Key != row.Value))
        {
            throw new InvalidDataException("Unexpected ordered query results.");
        }
    }

    private static async Task VerifyPagesAsync(INamedCache<int, long?> cache,
        Filter<long?> range, CancellationToken token)
    {
        var keys = new List<int>();
        await foreach (var page in cache.ScanPagesAsync(8, cancellationToken: token))
        {
            if (page.Count is < 1 or > 8 || page.Any(row => row.Key == 0 ? row.Value != null : row.Key != row.Value))
            {
                throw new InvalidDataException("Invalid page size or value.");
            }
            keys.AddRange(page.Select(row => row.Key));
        }
        if (!keys.Order().SequenceEqual(Enumerable.Range(0, 31)))
        {
            throw new InvalidDataException("Missing or duplicate scan results.");
        }
        try
        {
            await cache.QueryAsync(range, 3, token);
            throw new InvalidDataException("A complete query returned a partial result.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("exceeded"))
        {
            // A known overflow must leave the cache usable.
        }
    }
}
