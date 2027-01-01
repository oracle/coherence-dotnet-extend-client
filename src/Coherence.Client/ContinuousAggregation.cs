/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

namespace Oracle.Coherence.Client.Processing;

/// <summary>Definitions for aggregations maintained incrementally by storage members.</summary>
public static class ContinuousAggregations
{
    /// <summary>Count all entries, including mappings with null values.</summary>
    public static ContinuousAggregation<int> Count() => new(AggregateKind.Count);

    /// <summary>Sum numeric cache values as 64-bit integers. Empty caches return null.</summary>
    public static ContinuousAggregation<long?> LongSum() => new(AggregateKind.LongSum);
}

/// <summary>A reusable definition, without an active cache registration.</summary>
public sealed class ContinuousAggregation<TResult>
{
    internal ContinuousAggregation(AggregateKind kind) => Kind = kind;
    internal AggregateKind Kind { get; }
}

internal enum AggregateKind { Count, LongSum }
internal enum AggregateAction { Register, Query, Remove }

/// <summary>A cache-bound handle for a cluster-wide aggregation.</summary>
/// <remarks>
/// Equal definitions on the same cache share one registration. Dispose releases
/// only this handle. Explicit removal affects every caller of that definition.
/// </remarks>
public interface IContinuousAggregator<TResult> : IAsyncDisposable
{
    /// <summary>Collect the current result from storage members.</summary>
    Task<TResult> AggregateAsync(CancellationToken cancellationToken = default);

    /// <summary>Remove the shared definition from the cluster and invalidate this handle.</summary>
    Task RemoveAsync(CancellationToken cancellationToken = default);
}

internal sealed class ContinuousAggregator<TResult>(
    Func<AggregateAction, CancellationToken, Task<object?>> execute) : IContinuousAggregator<TResult>
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    private bool _removed;

    public async Task<TResult> AggregateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed || _removed, this);
            var result = await execute(AggregateAction.Query, cancellationToken).ConfigureAwait(false);
            if (result is TResult typed)
            {
                return typed;
            }
            if (result is null && default(TResult) is null)
            {
                return default!;
            }
            throw new InvalidCastException(
                $"Expected {typeof(TResult).FullName} but received {result?.GetType().FullName ?? "null"}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_removed)
            {
                return;
            }
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                await execute(AggregateAction.Remove, cancellationToken).ConfigureAwait(false);
                _removed = true;
            }
            catch (UncertainMutationException)
            {
                // Do not allow a queued removal to replay an unconfirmed request.
                _disposed = true;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _disposed = true;
        _gate.Release();
    }
}
