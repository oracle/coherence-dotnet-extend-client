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

internal static class RegexQueryChecks
{
    internal static async Task VerifyAsync(ICoherenceSession session)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var cache = await session.GetCacheAsync<int, string?>($"dist-regex-{Guid.NewGuid():N}", token);
        var text = Extractors.Identity<string?>();
        // Java's quoting syntax is not a .NET regular expression. Only the server may parse it.
        var literal = text.Matches(@"(?i)\Qpart[1].\E");
        try
        {
            await cache.PutAsync(1, "PART[1].", token);
            await cache.PutAsync(2, "PART[1].extra", token);
            await cache.PutAsync(3, null, token);
            await cache.PutAsync(4, "null", token);
            await cache.PutAsync(5, "", token);

            var row = (await cache.QueryAsync(literal, 1, token)).Single();
            if (row.Key != 1 || row.Value != "PART[1]." ||
                (await cache.QueryAsync(text.Matches(""), 1, token)).Single().Key != 5)
            {
                throw new InvalidDataException("Java regex did not match the entire value.");
            }

            var both = text.Matches("null");
            var onlyString = both.And(text.NotEqualTo(null));
            if (await cache.AggregateAsync(Aggregations.Count(), both, token) != 2 ||
                (await cache.QueryAsync(onlyString, 1, token)).Single().Key != 4)
            {
                throw new InvalidDataException("Regex matching disagreed with Java null conversion.");
            }

            await cache.PutAsync(1, "part1.", token);
            if (await cache.AggregateAsync(Aggregations.Count(), literal, token) != 0)
            {
                throw new InvalidDataException("The reused regex lost its Java quoting.");
            }
            Console.WriteLine("Verified Java regex quoting, full matches, empty patterns and mapped nulls.");
        }
        finally
        {
            await cache.ClearAsync(token);
        }
    }
}
