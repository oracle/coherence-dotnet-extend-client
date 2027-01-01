/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Events;

namespace Oracle.Coherence.Client.Views;

/// <summary>Local read caching on a typed handle with an acknowledged entry listener.</summary>
public static class NearCacheExtensions
{
    /// <summary>Subscribe before allowing reads and retain up to <paramref name="capacity"/> mappings.</summary>
    /// <remarks>
    /// Use immutable keys whose default equality matches their serialized identity and treat returned
    /// values as immutable. A hit may lag a server update until its invalidation is processed.
    /// Reopen after a listener gap. The caller retains ownership of the remote cache.
    /// </remarks>
    public static async Task<NearCache<TKey, TValue>> OpenNearCacheAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, int capacity, int eventCapacity = 256,
        CancellationToken cancellationToken = default) where TKey : notnull, IEquatable<TKey>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        var events = await cache.SubscribeAsync(eventCapacity, cancellationToken).ConfigureAwait(false);
        return new(cache, events, capacity);
    }
}

/// <summary>A bounded, read-through near cache with least-recently-used eviction.</summary>
public sealed class NearCache<TKey, TValue> : IAsyncDisposable where TKey : notnull, IEquatable<TKey>
{
    private readonly INamedCache<TKey, TValue> _cache;
    private readonly CacheSubscription<TKey, TValue> _events;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<Slot>> _slots = new();
    private readonly LinkedList<Slot> _order = new();
    private bool _closed;

    internal NearCache(INamedCache<TKey, TValue> cache, CacheSubscription<TKey, TValue> events, int capacity)
    {
        _cache = cache;
        _events = events;
        _capacity = capacity;
        Completion = ObserveAsync();
    }

    /// <summary>Completes on release or disposal. A listener gap faults the task and disables reads.</summary>
    public Task Completion { get; }

    /// <summary>Evict a local mapping or prevent an outstanding read from filling it.</summary>
    public void Invalidate(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_slots.Remove(key, out var slot))
            {
                _order.Remove(slot);
            }
        }
    }

    /// <summary>Return a local hit or read the backing cache. Missing entries are never retained.</summary>
    public async Task<CacheValue<TValue>> GetAsync(TKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        LinkedListNode<Slot> pending;
        lock (_gate)
        {
            CheckActive();
            if (_slots.TryGetValue(key, out var current))
            {
                _order.Remove(current);
                if (current.Value.Entry.Found)
                {
                    _order.AddLast(current);
                    return current.Value.Entry;
                }
                _slots.Remove(key);
            }
            if (_slots.Count == _capacity)
            {
                _slots.Remove(_order.First!.Value.Key);
                _order.RemoveFirst();
            }
            // Every miss gets a unique slot. Concurrent reads have independent
            // cancellation and only the latest surviving slot can install a value.
            pending = _order.AddLast(new Slot(key));
            _slots.Add(key, pending);
        }

        CacheValue<TValue> result = default;
        try
        {
            result = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                CheckActive();
                if (pending.List != null && result.Found)
                {
                    pending.Value.Entry = result;
                }
            }
            return result;
        }
        finally
        {
            // A missing value, cancellation or failed lookup cannot remove a
            // newer slot installed for the same key while this request was pending.
            if (!result.Found)
            {
                lock (_gate)
                {
                    if (pending.List != null)
                    {
                        _slots.Remove(key);
                        _order.Remove(pending);
                    }
                }
            }
        }
    }

    private void CheckActive()
    {
        // The transport can signal a gap before the observer gets another turn.
        if (_events.Completion.Exception is { } failure)
        {
            throw new IOException("Near cache invalidation stopped. Open a new near cache.", failure.InnerException);
        }
        ObjectDisposedException.ThrowIf(_closed || _events.Completion.IsCompleted, this);
        _ = ((IEventSource)_cache).Events; // Check release and pending or uncertain destruction, even on a hit.
    }

    private async Task ObserveAsync()
    {
        try
        {
            await foreach (var change in _events.ReadAllAsync().ConfigureAwait(false))
            {
                Invalidate(change.Key);
            }
        }
        finally
        {
            lock (_gate)
            {
                _closed = true;
                _slots.Clear();
                _order.Clear();
            }
        }
    }

    /// <summary>Discard the local state and relinquish this subscription without releasing the cache.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
        }
        try
        {
            await _events.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private sealed class Slot(TKey key)
    {
        internal TKey Key { get; } = key;
        internal CacheValue<TValue> Entry { get; set; }
    }
}
