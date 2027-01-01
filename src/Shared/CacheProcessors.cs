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

    // ConditionalProcessor.processAll omits absent keys. The outer composite runs
    // its single-entry process for every key, giving us a verifiable result for
    // each one: [null] for absent, [[value]] for present, including [[null]].
    internal static IEntryProcessor CreateBatch(ProcessorDefinition definition) =>
        new CompositeProcessor([Create(definition)]);

    internal static CacheValue<TResult> Read<TResult>(object? response) => response switch
    {
        null => default,
        object?[] { Length: 1 } values => new(true, QueryResult.Read<TResult>(values[0])),
        _ => throw new InvalidDataException("Invalid entry processor response.")
    };
}

/// <summary>Match one reply per serialized key and preserve the original caller's keys.</summary>
internal sealed class ProcessorBatch<TBinary, TKey, TResult> where TBinary : notnull where TKey : notnull
{
    private readonly Dictionary<TBinary, TKey> _pending = new();
    private readonly Dictionary<TKey, TResult> _results = new();
    private readonly Func<TBinary, TBinary>? _normalize;

    internal ProcessorBatch(IReadOnlyCollection<TKey> keys, Func<TKey, TBinary> encode, CancellationToken token,
        Func<TBinary, TBinary>? normalize = null)
    {
        _normalize = normalize;
        Keys = new(keys.Count);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            var binary = encode(key);
            if (_pending.TryAdd(Normalize(binary), key))
            {
                Keys.Add(binary);
            }
        }
    }

    internal List<TBinary> Keys { get; }

    // Extend routes decorated keys, but the proxy can return the undecorated form.
    private TBinary Normalize(TBinary key) => _normalize == null ? key : _normalize(key);

    internal void Receive(TBinary binary, object? response)
    {
        if (!_pending.Remove(Normalize(binary), out var key) || response is not object?[] { Length: 1 } row)
        {
            throw new InvalidDataException("Unexpected, duplicate or malformed processor result.");
        }
        var value = CacheProcessors.Read<TResult>(row[0]);
        if (value.Found)
        {
            _results.Add(key, value.Value!);
        }
    }

    internal IReadOnlyDictionary<TKey, TResult> Complete() => _pending.Count == 0
        ? _results
        : throw new InvalidDataException("Incomplete batch processor results.");
}
