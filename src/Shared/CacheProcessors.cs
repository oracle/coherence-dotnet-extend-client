/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Net.Cache;
using Tangosol.Util.Extractor;
using Tangosol.Util.Filter;
using Tangosol.Util.Processor;

namespace Oracle.Coherence.Client;

internal static class CacheProcessors
{
    internal static IEntryProcessor Create(ProcessorDefinition definition)
    {
        IEntryProcessor processor = definition switch
        {
            ExtractValue read => new ExtractorProcessor(CacheQueries.Extract(read.Projection)),
            ExtractFragment fragment => new ExtractorProcessor(new FragmentExtractor(
                CacheQueries.Extract(fragment.First), CacheQueries.Extract(fragment.Second))),
            IncrementValue add => new NumberIncrementor((string)null!, add.Delta, add.ReturnPrevious),
            MultiplyValue multiply => new NumberMultiplier((string)null!, multiply.Factor, multiply.ReturnPrevious),
            _ => throw new NotSupportedException("Unknown processor definition.")
        };
        // An absent key returns null. A processor returning null produces [null].
        return new ConditionalProcessor(PresentFilter.Instance, new CompositeProcessor([processor]));
    }

    // ConditionalProcessor.processAll omits absent keys. The outer composite runs
    // its single-entry process for every key, giving us a verifiable result for
    // each one: [null] for absent, [[value]] for present, including [[null]].
    internal static IEntryProcessor CreateBatch(ProcessorDefinition definition) =>
        new CompositeProcessor([Create(definition)]);
}
