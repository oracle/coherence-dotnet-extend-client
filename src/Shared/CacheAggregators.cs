/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Tangosol.Net.Cache;
using Tangosol.Util.Aggregator;
using Tangosol.Util.Extractor;

namespace Oracle.Coherence.Client;

/// <summary>Map typed definitions to identical POF aggregators on both providers.</summary>
internal static class CacheAggregators
{
    internal static IEntryAggregator Create(AggregateKind kind) => kind switch
    {
        AggregateKind.Count => new Count(),
        AggregateKind.LongSum => new LongSum(IdentityExtractor.Instance),
        _ => throw new NotSupportedException($"Unsupported aggregation {kind}.")
    };
}
