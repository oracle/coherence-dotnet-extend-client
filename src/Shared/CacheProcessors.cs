/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Net.Cache;
using Tangosol.Util.Filter;
using Tangosol.Util.Processor;

namespace Oracle.Coherence.Client;

/// <summary>Dispatch both conditional writes and typed operations through the provider's Invoke request.</summary>
internal abstract class ProcessorDispatch
{
    public Task<bool> TryMutateAsync(object key, CacheValue<object?> expected,
        CacheValue<object?> replacement, CancellationToken token) =>
        InvokeCoreAsync(key, ConditionalMutation.Create(expected, replacement), true, ConditionalMutation.Applied, token);

    public Task<CacheValue<TResult>> InvokeAsync<TResult>(object key, ProcessorDefinition definition,
        CancellationToken token) =>
        InvokeCoreAsync(key, CacheProcessors.Create(definition), definition.Mutates, CacheProcessors.Read<TResult>, token);

    protected abstract Task<TResult> InvokeCoreAsync<TResult>(object key, IEntryProcessor processor, bool mutation,
        Func<object?, TResult> read, CancellationToken token);
}

/// <summary>Both transports send the same POF entry processors.</summary>
internal static class CacheProcessors
{
    internal static IEntryProcessor Create(ProcessorDefinition definition)
    {
        IEntryProcessor processor = definition switch
        {
            ExtractValue read => new ExtractorProcessor(CacheQueries.Extract(read.Projection)),
            IncrementValue add => new NumberIncrementor((string)null!, add.Delta, add.ReturnPrevious),
            MultiplyValue multiply => new NumberMultiplier((string)null!, multiply.Factor, multiply.ReturnPrevious),
            _ => throw new NotSupportedException("Unknown processor definition.")
        };
        // An absent key returns null. A processor returning null produces [null].
        return new ConditionalProcessor(PresentFilter.Instance, new CompositeProcessor([processor]));
    }

    internal static CacheValue<TResult> Read<TResult>(object? response) => response switch
    {
        null => default,
        object?[] { Length: 1 } values => new(true, QueryResult.Read<TResult>(values[0])),
        _ => throw new InvalidDataException("Invalid entry processor response.")
    };
}
