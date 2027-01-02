/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Topics;

namespace Oracle.Coherence.Client;

/// <summary>Bootstrap for independent Coherence client sessions.</summary>
public static class Coherence
{
    /// <summary>Start configuring a new session, with no implicit transport.</summary>
    public static CoherenceBuilder CreateBuilder() => new();
}

/// <summary>Configures a session using a single provider.</summary>
public sealed class CoherenceBuilder
{
    private Func<CancellationToken, Task<ISessionTransport>>? _connect;

    internal CoherenceBuilder() { }

    internal CoherenceBuilder UseProvider(Func<CancellationToken, Task<ISessionTransport>> connect)
    {
        if (Interlocked.CompareExchange(ref _connect, connect, null) is not null)
        {
            throw new InvalidOperationException("A transport provider has already been selected.");
        }
        return this;
    }

    /// <summary>Open an independently owned session using the selected provider.</summary>
    /// <remarks>Providers may defer network connections until a named resource is acquired.</remarks>
    public async Task<ICoherenceSession> ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connect = _connect ?? throw new InvalidOperationException("Select a transport provider before connecting.");
        return new CoherenceSession(await connect(cancellationToken).ConfigureAwait(false));
    }
}

/// <summary>Access to named resources sharing one transport and configuration.</summary>
public interface ICoherenceSession : IAsyncDisposable
{
    /// <summary>Acquire or reuse a typed handle. Release it before changing its types.</summary>
    Task<INamedCache<TKey, TValue>> GetCacheAsync<TKey, TValue>(
        string name, CancellationToken cancellationToken = default) where TKey : notnull;

    /// <summary>Acquire a shared typed topic. Dispose it before changing its value type.</summary>
    /// <remarks>Topic negotiation is separate from cache access and may be unavailable.</remarks>
    Task<INamedTopic<T>> GetTopicAsync<T>(string name, CancellationToken cancellationToken = default) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<INamedTopic<T>>(cancellationToken)
            : Task.FromException<INamedTopic<T>>(new NotSupportedException("This session does not support topics."));
}

/// <summary>A cache entry, distinguishing a missing mapping from a stored null or default.</summary>
/// <param name="Found">Whether the mapping exists.</param>
/// <param name="Value">The stored value, or the default for a missing mapping.</param>
public readonly record struct CacheValue<T>(bool Found, T? Value);

/// <summary>A typed cache handle owned by a session.</summary>
/// <remarks>Disposing a handle releases it without removing server data.</remarks>
public interface INamedCache<TKey, TValue> : IAsyncDisposable where TKey : notnull
{
    /// <summary>The configured cache name.</summary>
    string Name { get; }

    /// <summary>Whether this handle has been released locally, including by session disposal.</summary>
    bool IsReleased { get; }

    /// <summary>
    /// The last observed destruction state of this cache handle. Null means the provider
    /// cannot tell, for example after a disconnect. Extend infers destruction from a peer
    /// close without a cause on a live connection. Reading this property never reconnects.
    /// </summary>
    bool? IsDestroyed { get; }

    /// <summary>Remove every mapping, preserving normal entry removal notifications.</summary>
    Task ClearAsync(CancellationToken cancellationToken = default);

    /// <summary>Remove every mapping without per-entry removal notifications.</summary>
    Task TruncateAsync(CancellationToken cancellationToken = default);

    /// <summary>Destroy the named cache and its data across the cluster.</summary>
    /// <remarks>Requires a live binding. After success or an uncertain outcome, release this
    /// handle before reacquiring the cache. Coordinate destruction with all other clients.</remarks>
    Task DestroyAsync(CancellationToken cancellationToken = default);

    /// <summary>Ask the server whether the cache is ready to service requests.</summary>
    /// <exception cref="NotSupportedException">The provider or proxy lacks readiness support.</exception>
    Task<bool> IsReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>Register or open a shared maintained aggregate on this cache.</summary>
    /// <exception cref="NotSupportedException">The provider, proxy or storage service lacks support.</exception>
    Task<IContinuousAggregator<TResult>> RegisterContinuousAggregationAsync<TResult>(
        ContinuousAggregation<TResult> definition, CancellationToken cancellationToken = default);

    /// <summary>Read presence and value together in a single request.</summary>
    Task<CacheValue<TValue>> GetAsync(TKey key, CancellationToken cancellationToken = default);

    /// <summary>Read a set of keys in one request. Missing keys are omitted. A stored null is present.</summary>
    /// <remarks>Duplicate keys are read once. The first caller object for each serialized key is returned.</remarks>
    Task<IReadOnlyDictionary<TKey, TValue>> GetAllAsync(
        IReadOnlyCollection<TKey> keys, CancellationToken cancellationToken = default);

    /// <summary>Insert or overwrite a mapping using the cache's default expiry.</summary>
    Task PutAsync(TKey key, TValue value, CancellationToken cancellationToken = default);

    /// <summary>Write a mapping with a server-side lifetime, rounded up to whole milliseconds.</summary>
    /// <remarks>Zero uses the cache default. Timeout.InfiniteTimeSpan requests no expiry.</remarks>
    Task PutWithExpiryAsync(TKey key, TValue value, TimeSpan expiry, CancellationToken cancellationToken = default);

    /// <summary>Write mappings in one request using the cache's default expiry.</summary>
    /// <remarks>The batch is not atomic across keys. A lost reply can leave any subset applied.</remarks>
    Task PutAllAsync(IReadOnlyDictionary<TKey, TValue> entries, CancellationToken cancellationToken = default);

    /// <summary>Atomically insert a value only if the key is absent. A stored null blocks insertion.</summary>
    Task<bool> TryAddAsync(TKey key, TValue value, CancellationToken cancellationToken = default);

    /// <summary>Atomically replace a present mapping if its value equals the comparison value on the server.</summary>
    Task<bool> TryUpdateAsync(TKey key, TValue newValue, TValue comparisonValue,
        CancellationToken cancellationToken = default);

    /// <summary>Atomically remove a present mapping if its value equals the comparison value on the server.</summary>
    Task<bool> TryRemoveAsync(TKey key, TValue comparisonValue, CancellationToken cancellationToken = default);

    /// <summary>Remove the mapping, if present.</summary>
    Task RemoveAsync(TKey key, CancellationToken cancellationToken = default);

    /// <summary>Release this shared handle without destroying the cache.</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);
}

/// <summary>The client lost confirmation of a dispatched mutation. Its effect is unknown.</summary>
/// <remarks>Reconcile the outcome before deciding whether to issue another write.</remarks>
public sealed class UncertainMutationException : Exception
{
    internal UncertainMutationException(string cache, Exception cause)
        : base($"The server may have applied the mutation on cache '{cache}'.", cause) { }
}
