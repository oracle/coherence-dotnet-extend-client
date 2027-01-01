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
}
