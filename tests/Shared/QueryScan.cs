/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Query;
using Tangosol.IO.Pof;
using Tangosol.Util;

namespace Tangosol.Client;

/// <summary>Exercise the provider's wire continuation instead of only splitting one transfer locally.</summary>
internal static class QueryScan
{
    internal static async Task VerifyAsync(ICoherenceSession session)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var cache = await session.GetCacheAsync<int, string>($"dist-typed-scan-{Guid.NewGuid():N}", token);
        var entries = SelectPartitionKeys();
        try
        {
            await cache.PutAllAsync(entries, token);
            // The transfer ceiling is smaller than the whole result. Public
            // page boundaries deliberately differ from server batch boundaries.
            await foreach (var page in cache.ScanPagesAsync(31, maxTransferRows: 200, cancellationToken: token))
            {
                if (page.Count is < 1 or > 31)
                {
                    throw new InvalidDataException("Unexpected application page size.");
                }
                foreach (var (key, value) in page)
                {
                    if (!entries.Remove(key, out var expected) || value != expected)
                    {
                        throw new InvalidDataException("Duplicate or mismatched mapping during scan.");
                    }
                }
            }
            if (entries.Count != 0)
            {
                throw new InvalidDataException("The scan stopped before returning all mappings.");
            }
        }
        finally
        {
            await cache.ClearAsync();
        }
    }

    private static Dictionary<int, string> SelectPartitionKeys()
    {
        // Both Java fixtures use 257 partitions. Seed every partition so the
        // first one sampled by the proxy always contains a representative row.
        const int partitions = 257;
        var context = new ConfigurablePofContext();
        var entries = Enumerable.Range(1, 10_000)
            .DistinctBy(key => SerializationHelper.ToBinary(key, context).CalculateNaturalPartition(partitions))
            .Take(partitions)
            .ToDictionary(key => key, key => key.ToString().PadRight(8192, 'x'));
        if (entries.Count != partitions)
        {
            throw new InvalidDataException("Failed to select a key in each partition.");
        }
        return entries;
    }
}
