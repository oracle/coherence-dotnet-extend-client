/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;

namespace Oracle.Coherence.Client;

/// <summary>Dispatch and result semantics are independent of the provider's processor representation.</summary>
internal abstract class ProcessorDispatch<TProcessor>
{
    protected abstract TProcessor CreateMutation(CacheValue<object?> expected, CacheValue<object?> replacement);
    protected abstract TProcessor CreateProcessor(ProcessorDefinition definition);

    public Task<bool> TryMutateAsync(object key, CacheValue<object?> expected,
        CacheValue<object?> replacement, CancellationToken token) =>
        InvokeCoreAsync(key, CreateMutation(expected, replacement), true, Applied, null, token);

    public Task<CacheValue<TResult>> InvokeAsync<TResult>(object key, ProcessorDefinition definition,
        CancellationToken token) =>
        InvokeCoreAsync(key, CreateProcessor(definition), definition.Mutates, ProcessorResult.Read<TResult>,
            definition.Decoder, token);

    protected abstract Task<TResult> InvokeCoreAsync<TResult>(object key, TProcessor processor, bool mutation,
        Func<object?, TResult> read, ProcessorDecoder? decoder, CancellationToken token);

    private static bool Applied(object? result) => result switch
    {
        null => false,
        object?[] { Length: 1 } values when values[0] is null => true,
        _ => throw new InvalidDataException("Invalid conditional mutation response.")
    };
}

internal static class ProcessorResult
{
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
        var value = ProcessorResult.Read<TResult>(row[0]);
        if (value.Found)
        {
            _results.Add(key, value.Value!);
        }
    }

    internal IReadOnlyDictionary<TKey, TResult> Complete() => _pending.Count == 0
        ? _results
        : throw new InvalidDataException("Incomplete batch processor results.");
}
