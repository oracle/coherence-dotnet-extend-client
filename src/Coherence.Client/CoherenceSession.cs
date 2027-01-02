/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Client.Topics;

namespace Oracle.Coherence.Client;

// Only the provider translates these operations into protocol messages.
internal interface ISessionTransport : IAsyncDisposable
{
    Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token);
}

internal interface ICacheTransport : IAsyncDisposable
{
    bool? IsDestroyed => null;
    Task ClearAsync(bool truncate, CancellationToken token);
    Task DestroyAsync(CancellationToken token);
    Task<bool> IsReadyAsync(CancellationToken token) =>
        token.IsCancellationRequested
            ? Task.FromCanceled<bool>(token)
            : Task.FromException<bool>(new NotSupportedException("This provider does not support cache readiness."));

    Task<object?> ContinuousAggregationAsync(AggregateKind kind, AggregateAction action, CancellationToken token) =>
        Task.FromException<object?>(new NotSupportedException("This provider does not support continuous aggregation."));

    Task<CacheValue<object?>> GetAsync(object key, CancellationToken token);
    Task<IReadOnlyDictionary<TKey, object?>> GetAllAsync<TKey>(IReadOnlyCollection<TKey> keys, CancellationToken token)
        where TKey : notnull;
    Task PutAsync(object key, object? value, long expiryMillis, CancellationToken token);
    Task PutAllAsync<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> entries, CancellationToken token)
        where TKey : notnull;
    Task<bool> TryMutateAsync(object key, CacheValue<object?> expected, CacheValue<object?> replacement,
        CancellationToken token);
    Task RemoveAsync(object key, CancellationToken token);
}

internal sealed class CoherenceSession(ISessionTransport transport) : ICoherenceSession
{
    // A slow topic handshake must not serialize unrelated cache acquisitions.
    private readonly TopicRegistry _topics = new(transport);

    public Task<INamedTopic<T>> GetTopicAsync<T>(string name, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
        return _topics.GetAsync<T>(name, cancellationToken);
    }

    // Serialize resource ownership changes, never cache reads and writes.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Dictionary<string, CacheHandle> _caches = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _disposeGate = new();
    private Task? _disposal;
    private volatile bool _disposed;

    public async Task<INamedCache<TKey, TValue>> GetCacheAsync<TKey, TValue>(
        string name, CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_caches.TryGetValue(name, out var existing))
            {
                return existing as NamedCache<TKey, TValue>
                    ?? throw new InvalidOperationException($"Cache '{name}' is already open with different types.");
            }

            var cache = await transport.OpenCacheAsync(name, linked.Token).ConfigureAwait(false);
            if (linked.IsCancellationRequested)
            {
                await cache.DisposeAsync().ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
            }
            var handle = new NamedCache<TKey, TValue>(this, name, cache);
            _caches.Add(name, handle);
            return handle;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task ReleaseAsync(CacheHandle handle, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A late dispose of an old handle must never release its replacement.
            if (_caches.TryGetValue(handle.Name, out var current) && ReferenceEquals(current, handle))
            {
                _caches.Remove(handle.Name);
                await handle.CloseAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            return new(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var closingTopics = _topics.DisposeAsync().AsTask();
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _disposed = true;
            try
            {
                await Task.WhenAll(_caches.Values.Select(handle => handle.CloseAsync()).Append(closingTopics))
                    .ConfigureAwait(false);
            }
            finally
            {
                _caches.Clear();
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
            _shutdown.Dispose();
        }
    }

    private abstract class CacheHandle(CoherenceSession owner, string name, ICacheTransport cache) : IEventSource
    {
        private readonly CacheSubscriptions _events = new(cache, owner._shutdown.Token);

        CacheSubscriptions IEventSource.Events
        {
            get
            {
                _ = ActiveCache;
                return _events;
            }
        }

        private volatile bool _released;

        public string Name { get; } = name;

        public bool IsReleased => _released || owner._disposed;

        private enum Destruction { None, Pending, Confirmed, Uncertain }
        private volatile Destruction _destruction;

        public bool? IsDestroyed => _destruction switch
        {
            Destruction.Confirmed => true,
            Destruction.Uncertain when cache.IsDestroyed != true => null,
            _ => cache.IsDestroyed
        };

        public Task ClearAsync(CancellationToken cancellationToken = default) =>
            ActiveCache.ClearAsync(false, cancellationToken);

        public Task TruncateAsync(CancellationToken cancellationToken = default) =>
            ActiveCache.ClearAsync(true, cancellationToken);

        public async Task DestroyAsync(CancellationToken cancellationToken = default)
        {
            // Extend destroys by name. Never allow release and reacquisition to
            // replace this handle between checking ownership and sending the request.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner._shutdown.Token);
            await owner._lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                var target = ActiveCache;
                if (target.IsDestroyed != false)
                {
                    throw new InvalidOperationException("Destroy requires a live cache. Release and reacquire the handle.");
                }
                _destruction = Destruction.Pending;
                try
                {
                    await target.DestroyAsync(linked.Token).ConfigureAwait(false);
                    _destruction = Destruction.Confirmed;
                }
                catch (UncertainMutationException)
                {
                    _destruction = Destruction.Uncertain;
                    throw;
                }
                catch
                {
                    _destruction = Destruction.None;
                    throw;
                }
            }
            finally
            {
                owner._lifecycle.Release();
            }
        }

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) =>
            ActiveCache.IsReadyAsync(cancellationToken);

        protected ICacheTransport ActiveCache
        {
            get
            {
                ObjectDisposedException.ThrowIf(IsReleased, this);
                if (_destruction != Destruction.None)
                {
                    throw new InvalidOperationException("Destroy was requested. Release this handle before reacquiring it.");
                }
                return cache;
            }
        }

        public Task ReleaseAsync(CancellationToken cancellationToken = default) =>
            owner.ReleaseAsync(this, cancellationToken);

        public ValueTask DisposeAsync() => new(ReleaseAsync());

        internal async Task CloseAsync()
        {
            _released = true;
            try
            {
                await _events.CloseAsync().ConfigureAwait(false);
            }
            finally
            {
                await cache.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class NamedCache<TKey, TValue>(CoherenceSession session, string name, ICacheTransport cache)
        : CacheHandle(session, name, cache), INamedCache<TKey, TValue>, IQueryTarget, IProcessorTarget where TKey : notnull
    {
        IQueryTransport? IQueryTarget.QueryTransport => ActiveCache as IQueryTransport;
        IProcessorTransport? IProcessorTarget.ProcessorTransport => ActiveCache as IProcessorTransport;

        public async Task<IContinuousAggregator<TResult>> RegisterContinuousAggregationAsync<TResult>(
            ContinuousAggregation<TResult> definition, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(definition);
            cancellationToken.ThrowIfCancellationRequested();
            Task<object?> Execute(AggregateAction action, CancellationToken token) =>
                ActiveCache.ContinuousAggregationAsync(definition.Kind, action, token);
            await Execute(AggregateAction.Register, cancellationToken).ConfigureAwait(false);
            return new ContinuousAggregator<TResult>(Execute);
        }

        public async Task<CacheValue<TValue>> GetAsync(TKey key, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            var entry = await ActiveCache.GetAsync(key, cancellationToken).ConfigureAwait(false);
            return entry.Found ? new(true, ReadValue(entry.Value)) : default;
        }

        public async Task<IReadOnlyDictionary<TKey, TValue>> GetAllAsync(
            IReadOnlyCollection<TKey> keys, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(keys);
            var cache = ActiveCache;
            cancellationToken.ThrowIfCancellationRequested();
            var distinct = new HashSet<TKey>();
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(key);
                distinct.Add(key);
            }
            if (distinct.Count == 0)
            {
                return new Dictionary<TKey, TValue>();
            }
            var entries = await cache.GetAllAsync(distinct, cancellationToken).ConfigureAwait(false);
            var result = new Dictionary<TKey, TValue>(entries.Count);
            foreach (var (key, value) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(key, ReadValue(value));
            }
            return result;
        }

        private TValue ReadValue(object? raw)
        {
            if (raw is TValue value)
            {
                return value;
            }
            if (raw is null && default(TValue) is null)
            {
                return default!;
            }
            throw new InvalidCastException(
                $"Cache '{Name}' returned {raw?.GetType().FullName ?? "null"} for {typeof(TValue).FullName}.");
        }

        public Task PutAsync(TKey key, TValue value, CancellationToken cancellationToken = default) =>
            PutWithExpiryAsync(key, value, TimeSpan.Zero, cancellationToken);

        public Task PutWithExpiryAsync(TKey key, TValue value, TimeSpan expiry, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            // Never round a positive lifetime down to the server's default (zero).
            long millis = expiry == Timeout.InfiniteTimeSpan ? -1
                : expiry < TimeSpan.Zero ? throw new ArgumentOutOfRangeException(nameof(expiry))
                : expiry == TimeSpan.Zero ? 0 : 1 + (expiry.Ticks - 1) / TimeSpan.TicksPerMillisecond;
            return ActiveCache.PutAsync(key, value, millis, cancellationToken);
        }

        public Task PutAllAsync(IReadOnlyDictionary<TKey, TValue> entries, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var cache = ActiveCache;
            cancellationToken.ThrowIfCancellationRequested();
            return entries.Count == 0 ? Task.CompletedTask : cache.PutAllAsync(entries, cancellationToken);
        }

        public Task<bool> TryAddAsync(TKey key, TValue value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return ActiveCache.TryMutateAsync(key, default, new(true, value), cancellationToken);
        }

        public Task<bool> TryUpdateAsync(TKey key, TValue newValue, TValue comparisonValue,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return ActiveCache.TryMutateAsync(key, new(true, comparisonValue), new(true, newValue), cancellationToken);
        }

        public Task<bool> TryRemoveAsync(TKey key, TValue comparisonValue, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return ActiveCache.TryMutateAsync(key, new(true, comparisonValue), default, cancellationToken);
        }

        public Task RemoveAsync(TKey key, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return ActiveCache.RemoveAsync(key, cancellationToken);
        }
    }
}
