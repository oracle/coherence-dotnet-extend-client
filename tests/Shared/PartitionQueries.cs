/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.IO.Pof;
using Tangosol.Util;

namespace Tangosol.Client;

/// <summary>Exercise the Java partition mask on both providers against the fixture's default key strategy.</summary>
internal static class PartitionQueries
{
    internal static async Task VerifyAsync(ICoherenceSession writer, ICoherenceSession reader)
    {
        const int count = 257;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string name = $"dist-typed-partitions-{Guid.NewGuid():N}";
        await using var seed = await writer.GetCacheAsync<int, long?>(name, token);
        var cache = await reader.GetCacheAsync<int, long?>(name, token);
        var context = new ConfigurablePofContext();
        int Partition(int key) => SerializationHelper.ToBinary(key, context).CalculateNaturalPartition(count);
        var entries = Enumerable.Range(1, 10_000).DistinctBy(Partition).Take(count)
            .ToDictionary(key => key, key => Partition(key) == 0 ? (long?)null : Partition(key));
        if (entries.Count != count)
        {
            throw new InvalidDataException("Expected one key per partition.");
        }

        try
        {
            await seed.PutAllAsync(entries, token);
            var value = Extractors.Identity<long?>();
            // Exercise the sign bit, a full word, word boundaries and the lone bit of the final word.
            int[] selected = [0, 1, 63, .. Enumerable.Range(64, 64), 128, 191, 192, 255, 256, 256];
            var all = Filters.Always<long?>().InPartitions(count, selected);
            var predicate = value.EqualTo(null).Or(value.AtLeast(63).And(value.LessThan(256)));
            var scoped = predicate.InPartitions(count, selected);
            var expected = entries.Where(pair => selected.Contains(Partition(pair.Key)))
                .OrderBy(pair => pair.Key).ToArray();
            var matching = expected.Where(pair => pair.Value is null or >= 63 and < 256).ToArray();
            var sum = expected.Sum(pair => pair.Value);
            Array.Fill(selected, 0); // The reusable definitions must own their selections.

            var rows = await cache.QueryOrderedAsync(scoped, matching.Length,
                (a, b) => a.Key.CompareTo(b.Key), token);
            if (!rows.SequenceEqual(matching) ||
                await cache.AggregateAsync(Aggregations.Count(), scoped, token) != matching.Length ||
                await cache.AggregateAsync(Aggregations.LongSum(), all, token) != sum)
            {
                throw new InvalidDataException("Partition routing disagreed with the expected query or aggregate.");
            }

            try
            {
                await cache.QueryAsync(all, 2, token);
                throw new InvalidDataException("A partitioned query returned a partial result.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("exceeded"))
            {
                // An effective inner LimitFilter returns exactly one extra row, never the full partition set.
            }

            var actual = await cache.QueryAsync(all, expected.Length, token);
            if (!actual.OrderBy(pair => pair.Key).SequenceEqual(expected) ||
                (await cache.QueryAsync(value.EqualTo(null).InPartitions(count, 0), 1, token)).Single().Value != null ||
                (await cache.QueryAsync(value.EqualTo(null).InPartitions(count, 256), 1, token)).Count != 0)
            {
                throw new InvalidDataException("A partitioned query reused page state or lost a null mapping.");
            }
            Console.WriteLine("Verified Java partition masks, bounded predicates, stored null, count and sum.");
        }
        finally
        {
            await seed.ClearAsync();
        }
    }
}
