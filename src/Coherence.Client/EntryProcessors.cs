/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Query;

namespace Oracle.Coherence.Client.Processing;

/// <summary>Server-side operations on an existing mapping, reusable across both providers.</summary>
public static partial class Processors
{
    /// <summary>Read a value or one of its properties on the storage member.</summary>
    public static EntryProcessor<TValue, TResult> Extract<TValue, TResult>(Extractor<TValue, TResult> extractor)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        return new(new ExtractValue(extractor.Projection));
    }

    /// <summary>Add to a signed 64-bit integer atomically, returning the updated or previous value.</summary>
    /// <remarks>Arithmetic follows Java long overflow semantics.</remarks>
    public static EntryProcessor<long, long> Increment(long delta = 1, bool returnPrevious = false) =>
        new(new IncrementValue(delta, returnPrevious));

    /// <summary>Multiply a signed 64-bit integer atomically, returning the updated or previous value.</summary>
    /// <remarks>Arithmetic follows Java long overflow semantics.</remarks>
    public static EntryProcessor<long, long> Multiply(long factor, bool returnPrevious = false) =>
        new(new MultiplyValue(factor, returnPrevious));
}

/// <summary>A portable operation for an entry of type <typeparamref name="TValue"/>.</summary>
public sealed class EntryProcessor<TValue, TResult>
{
    internal EntryProcessor(ProcessorDefinition definition) => Definition = definition;
    internal ProcessorDefinition Definition { get; }
}

/// <summary>Entry processing on storage members, atomic per key.</summary>
public static class CacheProcessorExtensions
{
    /// <summary>Invoke the processor only if the mapping exists, returning presence and result together.</summary>
    /// <remarks>A present mapping can yield a null result. A missing key is never inserted.</remarks>
    /// <exception cref="UncertainMutationException">A mutating request may have executed without a usable reply.</exception>
    public static Task<CacheValue<TResult>> InvokeAsync<TKey, TValue, TResult>(
        this INamedCache<TKey, TValue> cache, TKey key, EntryProcessor<TValue, TResult> processor,
        CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(processor);
        return GetTransport(cache, cancellationToken).InvokeAsync<TResult>(key, processor.Definition, cancellationToken);
    }

    /// <summary>Process the present keys in one server request and return their results, including nulls.</summary>
    /// <remarks>Missing keys are omitted. Duplicate keys are processed once. The first caller key is returned.
    /// Each entry is processed atomically. A failure can leave some entries updated.</remarks>
    /// <exception cref="UncertainMutationException">Some or all updates may have been applied. Reconcile
    /// the affected keys before retrying. The client never replays a batch.</exception>
    public static Task<IReadOnlyDictionary<TKey, TResult>> InvokeAllAsync<TKey, TValue, TResult>(
        this INamedCache<TKey, TValue> cache, IReadOnlyCollection<TKey> keys, EntryProcessor<TValue, TResult> processor,
        CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(processor);
        var transport = GetTransport(cache, cancellationToken);
        var distinct = new HashSet<TKey>();
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(key);
            distinct.Add(key);
        }
        return distinct.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<TKey, TResult>>(new Dictionary<TKey, TResult>())
            : transport.InvokeAllAsync<TKey, TResult>(distinct, processor.Definition, cancellationToken);
    }

    private static IProcessorTransport GetTransport<TKey, TValue>(INamedCache<TKey, TValue> cache,
        CancellationToken cancellationToken) where TKey : notnull
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transport = (cache as IProcessorTarget)?.ProcessorTransport
            ?? throw new NotSupportedException("This cache does not support entry processors.");
        if (cache.IsDestroyed == true)
        {
            throw new InvalidOperationException("The cache was destroyed. Release this handle before reacquiring it.");
        }
        return transport;
    }
}

// A server-owned result type can have a dedicated reader without changing the
// application's type registry. Both providers pass the same cache binary.
internal delegate object? ProcessorDecoder(ReadOnlySpan<byte> binary, bool batch);

internal abstract record ProcessorDefinition(bool Mutates)
{
    internal virtual ProcessorDecoder? Decoder => null;
}
internal sealed record ExtractValue(Projection Projection) : ProcessorDefinition(false);
internal sealed record IncrementValue(long Delta, bool ReturnPrevious) : ProcessorDefinition(true);
internal sealed record MultiplyValue(long Factor, bool ReturnPrevious) : ProcessorDefinition(true);

internal interface IProcessorTarget
{
    IProcessorTransport? ProcessorTransport { get; }
}

internal interface IProcessorTransport
{
    Task<CacheValue<TResult>> InvokeAsync<TResult>(object key, ProcessorDefinition definition, CancellationToken token);
    Task<IReadOnlyDictionary<TKey, TResult>> InvokeAllAsync<TKey, TResult>(IReadOnlyCollection<TKey> keys,
        ProcessorDefinition definition, CancellationToken token) where TKey : notnull;
}
