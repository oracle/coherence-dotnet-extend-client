/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Query;

namespace Oracle.Coherence.Client.Views;

/// <summary>A locally maintained query result that becomes unavailable while it is being rebuilt.</summary>
public sealed class RecoveringQueryView<TKey, TValue> : IAsyncDisposable where TKey : notnull
{
    private readonly INamedCache<TKey, TValue> _cache;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CacheSubscription<TKey, TValue>? _subscription;
    private IReadOnlyList<KeyValuePair<TKey, TValue>>? _snapshot;
    private int _recoveries;
    private bool _ended;
    private Task? _disposal;

    internal RecoveringQueryView(INamedCache<TKey, TValue> cache, Filter<TValue> filter, int maxResults,
        int maxRecoveries, Comparison<KeyValuePair<TKey, TValue>>? comparison, int eventCapacity)
    {
        _cache = cache;
        Completion = RunAsync(filter, maxResults, maxRecoveries, comparison, eventCapacity, _stop.Token);
    }

    /// <summary>Whether a complete snapshot is available without waiting for a refresh.</summary>
    public bool IsReady
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return Ready();
                }
                catch (InvalidOperationException)
                {
                    // Release, pending destruction and uncertain destruction invalidate local reads.
                    return false;
                }
            }
        }
    }

    /// <summary>Number of recovery attempts started, including the current attempt if any.</summary>
    public int RecoveryCount => Volatile.Read(ref _recoveries);

    /// <summary>Completes on disposal or cache release. A terminal failure faults this task.</summary>
    public Task Completion { get; }

    /// <summary>Wait for a complete result with no known outstanding invalidation.</summary>
    /// <remarks>
    /// Cancelling a wait leaves the view running. Treat keys and values as immutable.
    /// A returned snapshot can lag writes whose notifications have yet to arrive.
    /// </remarks>
    public async Task<IReadOnlyList<KeyValuePair<TKey, TValue>>> GetSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposal != null, this);
                if (_ended)
                {
                    break;
                }
                if (Ready())
                {
                    return _snapshot!;
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        await Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        throw new ObjectDisposedException(nameof(RecoveringQueryView<TKey, TValue>));
    }

    // The listener can report a gap or queue an event before RunAsync resumes.
    // The observer takes this same lock to clear _snapshot before draining the queue.
    private bool Ready()
    {
        if (_snapshot == null || _subscription == null || _disposal != null)
        {
            return false;
        }
        _ = ((IEventSource)_cache).Events;
        return _cache.IsDestroyed == false && !_subscription.Completion.IsCompleted
            && _subscription.Invalidations?.TryPeek(out _) == false;
    }

    private void Invalidate()
    {
        lock (_gate)
        {
            _snapshot = null;
            _subscription = null;
        }
    }

    private async Task RunAsync(Filter<TValue> filter, int maxResults, int maxRecoveries,
        Comparison<KeyValuePair<TKey, TValue>>? comparison, int eventCapacity, CancellationToken token)
    {
        try
        {
            while (true)
            {
                // Finish detaching the previous registration before starting a new one.
                await using var subscription = await _cache.SubscribeAsync(eventCapacity, token).ConfigureAwait(false);
                try
                {
                    await foreach (var rows in QueryViews.ObserveAsync(_cache, filter, maxResults, comparison,
                                       subscription, Invalidate, token).ConfigureAwait(false))
                    {
                        var snapshot = Array.AsReadOnly(rows.ToArray());
                        lock (_gate)
                        {
                            _subscription = subscription;
                            _snapshot = snapshot;
                            _changed.TrySetResult();
                            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        }
                    }
                    return;
                }
                catch (Exception error) when (_recoveries < maxRecoveries && !token.IsCancellationRequested &&
                                              LostListener(subscription, error))
                {
                    Interlocked.Increment(ref _recoveries);
                }
                finally
                {
                    Invalidate();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The view owns its cancellation source. Individual waits cannot stop the observer.
        }
        finally
        {
            lock (_gate)
            {
                _ended = true;
                _changed.TrySetResult();
            }
        }
    }

    private bool LostListener(CacheSubscription<TKey, TValue> subscription, Exception error)
    {
        if (_cache.IsReleased || _cache.IsDestroyed == true)
        {
            return false;
        }
        var gap = subscription.Completion.Exception?.InnerException;
        if (gap is IOException && (ReferenceEquals(error, gap) || ReferenceEquals(error, gap.InnerException)))
        {
            return true;
        }
        // Require both loss of the binding and a provider-recognized connection failure.
        // Query limits and user comparisons remain terminal even if a gap races them.
        return (gap != null || _cache.IsDestroyed == null)
            && (_cache as IQueryTarget)?.QueryTransport?.IsConnectionFailure(error) == true;
    }

    /// <summary>Stop the observer and relinquish its subscription, leaving the remote cache usable.</summary>
    /// <remarks>Disposal of an active view waits for cleanup and reports a failed listener removal.</remarks>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Preserve failures during teardown. A view that already ended reports its
        // original fault through Completion and GetSnapshotAsync only.
        var options = _ended ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None;
        _changed.TrySetResult();
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await Completion.ConfigureAwait(options);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
