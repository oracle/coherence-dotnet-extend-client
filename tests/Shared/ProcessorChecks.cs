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

namespace Tangosol.Client;

/// <summary>Run identical processor calls across two independently owned sessions.</summary>
internal static class ProcessorChecks
{
    internal static async Task VerifyAsync(ICoherenceSession first, ICoherenceSession second)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string name = $"dist-processor-{Guid.NewGuid():N}";
        const string key = "value";
        var increment = Processors.Increment();
        var previous = Processors.Increment(1, returnPrevious: true);
        await using var left = await first.GetCacheAsync<string, long>(name, token);
        await using var right = await second.GetCacheAsync<string, long>(name, token);
        try
        {
            if ((await left.InvokeAsync(key, increment, token)).Found || (await right.GetAsync(key, token)).Found)
            {
                throw new InvalidDataException("Increment created a missing mapping.");
            }

            const long start = 9_007_199_254_740_993L;
            await left.PutAsync(key, start, token);
            if (await right.InvokeAsync(key, increment, token) != new CacheValue<long>(true, start + 1) ||
                await left.InvokeAsync(key, Processors.Multiply(2, returnPrevious: true), token)
                    != new CacheValue<long>(true, start + 1) ||
                await right.GetAsync(key, token) != new CacheValue<long>(true, 2 * (start + 1)))
            {
                throw new InvalidDataException("A numeric processor lost precision or returned the wrong value.");
            }

            await left.PutAsync(key, 0L, token);
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
                (i % 2 == 0 ? left : right).InvokeAsync(key, previous, token)));
            if (!results.OrderBy(row => row.Value).SequenceEqual(
                    Enumerable.Range(0, 16).Select(i => new CacheValue<long>(true, i))) ||
                await right.InvokeAsync(key, Processors.Multiply(-1), token) != new CacheValue<long>(true, -16L))
            {
                throw new InvalidDataException("Concurrent increments lost updates.");
            }
        }
        finally
        {
            await left.RemoveAsync(key, token);
        }

        await using var text = await second.GetCacheAsync<string, string?>(name + "-text", token);
        var extract = Processors.Extract(Extractors.Identity<string?>());
        try
        {
            await text.PutAsync(key, null, token);
            var nullable = await text.InvokeAllAsync([key, "missing", key], extract, token);
            if (nullable.Count != 1 || !nullable.TryGetValue(key, out var value) || value != null)
            {
                throw new InvalidDataException("A batch omitted the stored null or included a missing entry.");
            }
            if (await text.InvokeAsync(key, extract, token) != new CacheValue<string?>(true, null) ||
                (await text.InvokeAsync("missing", extract, token)).Found)
            {
                throw new InvalidDataException("A null processor result lost presence.");
            }
        }
        finally
        {
            await text.RemoveAsync(key, token);
        }
    }

    internal static async Task VerifyBatchAsync(ICoherenceSession first, ICoherenceSession second)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string name = $"dist-processor-batch-{Guid.NewGuid():N}";
        await using var left = await first.GetCacheAsync<int, long>(name, token);
        await using var right = await second.GetCacheAsync<int, long>(name, token);
        var keys = Enumerable.Range(0, 37).ToArray();
        int[] requested = [.. keys, 17, 0, -1, 17];
        var previous = Processors.Increment(1, returnPrevious: true);
        try
        {
            if ((await right.InvokeAllAsync([], previous, token)).Count != 0 ||
                (await right.InvokeAllAsync(requested, previous, token)).Count != 0)
            {
                throw new InvalidDataException("An empty or absent batch produced results.");
            }
            await left.PutAllAsync(keys.ToDictionary(i => i, i => (long)i), token);
            var updates = await Task.WhenAll(left.InvokeAllAsync(requested, previous, token),
                right.InvokeAllAsync(requested, previous, token));
            var final = await right.InvokeAllAsync(requested, Processors.Multiply(-2), token);
            var observed = await left.GetAllAsync(requested, token);
            if (updates.Any(result => result.Count != keys.Length) || final.Count != keys.Length ||
                observed.Count != keys.Length || keys.Any(i =>
                    !updates.Select(result => result[i]).Order().SequenceEqual(new long[] { i, i + 1 }) ||
                    final[i] != -2L * (i + 2) || observed[i] != final[i]))
            {
                throw new InvalidDataException("A processor batch lost a result or executed more than once per key.");
            }
        }
        finally
        {
            await left.ClearAsync();
        }

        // A server rejection for one key does not imply rollback on the others.
        await using var writer = await first.GetCacheAsync<int, object>(name + "-mixed", token);
        await using var reader = await second.GetCacheAsync<int, long>(name + "-mixed", token);
        try
        {
            await writer.PutAsync(1, 41L, token);
            await writer.PutAsync(2, "wrong type", token);
            try
            {
                await reader.InvokeAllAsync([1, 2], previous, token);
                throw new InvalidDataException("The failed mutation returned a partial result.");
            }
            catch (UncertainMutationException)
            {
                if ((await reader.GetAsync(1, token)).Value is not (41 or 42) ||
                    !Equals((await writer.GetAsync(2, token)).Value, "wrong type"))
                {
                    throw new InvalidDataException("The failed batch was replayed or changed the invalid mapping.");
                }
            }
        }
        finally
        {
            await writer.ClearAsync();
        }
        Console.WriteLine("Verified bounded processor batches, per-key atomicity and partial failure handling.");
    }
}
