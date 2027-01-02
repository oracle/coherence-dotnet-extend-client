/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Events;

public static partial class CacheEvents
{
    /// <summary>
    /// Register for changes and request one server priming notification for a single key.
    /// </summary>
    /// <remarks>
    /// The ordinary full listener is acknowledged first. An isolated key registration supplies
    /// the initial observation. Concurrent changes can overlap that observation. The two streams
    /// have no common ordering or replay boundary. Every cache change counts toward capacity.
    /// </remarks>
    public static Task<PrimedKeySubscription<TKey, TValue>> SubscribePrimedKeyAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, TKey key, int capacity = 256,
        CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        cancellationToken.ThrowIfCancellationRequested();
        if (cache is not IEventSource source)
        {
            throw new NotSupportedException("This cache does not support entry events.");
        }
        return source.Events.SubscribePrimedKeyAsync<TKey, TValue>(key, capacity, cancellationToken);
    }
}

/// <summary>One server priming observation and a bounded single-reader stream of ordinary key changes.</summary>
public sealed class PrimedKeySubscription<TKey, TValue> : IAsyncDisposable where TKey : notnull
{
    private readonly CacheSubscription<TKey, TValue> _changes;

    internal PrimedKeySubscription(CacheSubscription<TKey, TValue> changes, CacheValue<TValue>? initial)
    {
        _changes = changes;
        Initial = initial;
    }

    /// <summary>
    /// The server's priming observation. A null result means the notification carried no value
    /// bytes and presence is unknown. An encoded null is a present mapping whose value is null.
    /// </summary>
    public CacheValue<TValue>? Initial { get; }

    /// <summary>Reports termination, including overflow, disconnection, truncation or destruction.</summary>
    public Task Completion => _changes.Completion;

    /// <summary>Read ordinary changes for the serialized key. Cancelling the read leaves the listener active.</summary>
    public IAsyncEnumerable<CacheEvent<TKey, TValue>> ReadAllAsync(CancellationToken cancellationToken = default) =>
        _changes.ReadAllAsync(cancellationToken);

    /// <summary>Remove this subscriber, awaiting removal of the last live listener.</summary>
    public ValueTask DisposeAsync() => _changes.DisposeAsync();
}

// Bound to the exact acknowledged registration, never a replacement cache generation.
internal interface IPrimingRegistration
{
    Task<PrimingReply> PrimeAsync(object key, CancellationToken token);
}

internal readonly record struct PrimingReply(EncodedEvent Entry, Func<object, bool> MatchesKey);

internal sealed class PrimingSignal(Func<object, bool> matchesKey)
{
    private readonly TaskCompletionSource<EncodedEvent?> _event =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Stop() => _event.TrySetResult(null);

    // Only a key notification with the explicit priming bit can reach this method.
    // A Java proxy may include zero placeholders for filters owned by other listeners.
    internal void Receive(EncodedEvent entry, bool hasFilter)
    {
        // Java can retain the synthetic and priming flag bits in a repeated update's ID.
        const int update = (int)CacheEventKind.Updated;
        const int repeatedUpdate = update | 8 | 64;
        if (hasFilter || !entry.Synthetic || entry.Expired || (int)entry.Kind is not (update or repeatedUpdate))
        {
            Stop();
            return;
        }
        _event.TrySetResult(entry);
    }

    internal async Task<PrimingReply> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        var entry = await _event.Task.WaitAsync(timeout, token).ConfigureAwait(false);
        if (entry is not { } change || !matchesKey(change.Key))
        {
            throw new IOException("The server did not supply a valid key priming event.");
        }
        return new(change, matchesKey);
    }
}

internal sealed partial class CacheSubscriptions
{
    internal async Task<PrimedKeySubscription<TKey, TValue>> SubscribePrimedKeyAsync<TKey, TValue>(
        TKey key, int capacity, CancellationToken token) where TKey : notnull
    {
        var (buffer, registration) = await OpenAsync(capacity, token).ConfigureAwait(false);
        var opening = OpenPrimedAsync();
        try
        {
            return await opening.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A private Extend channel may still be opening. Its owner must accept
            // and close a late channel even after the caller stops waiting.
            _ = CleanupAsync();
            throw;
        }
        catch
        {
            await RemoveAsync(buffer).ConfigureAwait(false);
            throw;
        }

        async Task CleanupAsync()
        {
            await RemoveAsync(buffer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<PrimedKeySubscription<TKey, TValue>> OpenPrimedAsync()
        {
            if (registration is not IPrimingRegistration source)
            {
                throw new NotSupportedException("This provider does not support key priming.");
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
            await CheckActiveAsync().ConfigureAwait(false);
            var pending = source.PrimeAsync(key, lifetime.Token);
            if (await Task.WhenAny(pending, buffer.Completion).ConfigureAwait(false) != pending)
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await CheckActiveAsync().ConfigureAwait(false);
            }
            var reply = await pending.ConfigureAwait(false);
            await CheckActiveAsync().ConfigureAwait(false);
            CacheValue<TValue>? initial = reply.Entry.NewValue == null
                ? null : reply.Entry.Value<TValue>(reply.Entry.NewValue);
            await CheckActiveAsync().ConfigureAwait(false);
            return new(new(this, buffer, reply.MatchesKey), initial);
        }

        async Task CheckActiveAsync()
        {
            token.ThrowIfCancellationRequested();
            shutdown.ThrowIfCancellationRequested();
            if (buffer.Completion.IsCompleted)
            {
                await buffer.Completion.ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(CacheSubscription<TKey, TValue>));
            }
        }
    }
}
