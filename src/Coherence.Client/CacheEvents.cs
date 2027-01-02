/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Oracle.Coherence.Client.Events;

/// <summary>The change to a cache mapping.</summary>
public enum CacheEventKind
{
    /// <summary>The key was absent before the change.</summary>
    Inserted = 1,
    /// <summary>The key was present before and after the change.</summary>
    Updated = 2,
    /// <summary>The key was removed.</summary>
    Deleted = 3
}

/// <summary>A full entry event, in the order received from the proxy.</summary>
/// <param name="Kind">The mapping change.</param>
/// <param name="Key">The affected key.</param>
/// <param name="OldValue">The mapping before the change, absent on insert.</param>
/// <param name="NewValue">The mapping after the change, absent on delete.</param>
/// <param name="IsSynthetic">Whether the server reported a synthetic event.</param>
/// <param name="IsExpired">Whether the server explicitly identified expiry.</param>
public sealed record CacheEvent<TKey, TValue>(CacheEventKind Kind, TKey Key,
    CacheValue<TValue> OldValue, CacheValue<TValue> NewValue, bool IsSynthetic, bool IsExpired)
    where TKey : notnull;

/// <summary>Listener operations for a typed cache.</summary>
public static partial class CacheEvents
{
    /// <summary>Wait for listener registration and return a bounded stream of full cache entry changes.</summary>
    /// <remarks>
    /// Each subscriber has a separate bounded buffer. Subscribers on one handle share a server
    /// registration. There is no initial snapshot, automatic re-registration or event replay.
    /// Cancellation affects only the registration wait.
    /// </remarks>
    /// <exception cref="NotSupportedException">The cache provider does not support entry events.</exception>
    public static Task<CacheSubscription<TKey, TValue>> SubscribeAsync<TKey, TValue>(
        this INamedCache<TKey, TValue> cache, int capacity = 256, CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        cancellationToken.ThrowIfCancellationRequested();
        if (cache is not IEventSource source)
        {
            throw new NotSupportedException("This cache does not support entry events.");
        }
        return source.Events.SubscribeAsync<TKey, TValue>(capacity, cancellationToken);
    }
}

/// <summary>A single-reader entry stream owned by the cache handle. Dispose it to unregister.</summary>
public sealed class CacheSubscription<TKey, TValue> : IAsyncDisposable where TKey : notnull
{
    private readonly CacheSubscriptions _owner;
    private readonly EventBuffer _buffer;
    private readonly Func<object, bool>? _matchesKey;
    private readonly Lock _gate = new();
    private Task? _disposal;
    private int _reading;

    internal CacheSubscription(CacheSubscriptions owner, EventBuffer buffer, Func<object, bool>? matchesKey = null)
    {
        _matchesKey = matchesKey;
        _owner = owner;
        _buffer = buffer;
    }

    /// <summary>
    /// Signals local termination. Fails with IOException on overflow, disconnection, destruction
    /// or truncation. After a gap, explicitly resubscribe and rebuild any dependent state.
    /// </summary>
    public Task Completion => _buffer.Completion;

    // A query view owns its subscription exclusively and only observes changes, never payloads.
    internal ChannelReader<EncodedEvent>? Invalidations => _buffer.Reader;

    /// <summary>
    /// Read changes until local removal or a failure. Cancellation stops this read only.
    /// Unread events are discarded on termination. A read in progress may already have an event.
    /// </summary>
    public async IAsyncEnumerable<CacheEvent<TKey, TValue>> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
        {
            throw new InvalidOperationException("This subscription already has a reader.");
        }
        try
        {
            var reader = _buffer.Reader;
            while (reader != null && await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Completion.IsCompleted || !reader.TryRead(out var entry))
                {
                    break;
                }
                CacheEvent<TKey, TValue> change;
                try
                {
                    if (_matchesKey != null && !_matchesKey(entry.Key))
                    {
                        continue;
                    }
                    // User POF code runs on the consumer, never on a connection's reader.
                    change = entry.Decode<TKey, TValue>();
                }
                catch (Exception error)
                {
                    _buffer.Stop(error);
                    throw;
                }
                yield return change;
            }
            await Completion.ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    /// <summary>
    /// Stop delivery and, for the last subscriber on a live connection, await the server's
    /// removal acknowledgement. Concurrent disposals share the same result.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new(_disposal ??= _owner.RemoveAsync(_buffer));
        }
    }
}

internal readonly record struct EncodedEvent(CacheEventKind Kind, object Key, object? OldValue,
    object? NewValue, bool Synthetic, bool Expired, Func<object?, object?> Deserialize)
{
    internal CacheEvent<TKey, TValue> Decode<TKey, TValue>() where TKey : notnull
    {
        if (Kind is not (CacheEventKind.Inserted or CacheEventKind.Updated or CacheEventKind.Deleted)
            || Deserialize(Key) is not TKey key)
        {
            throw new InvalidDataException("Unexpected entry event type or key.");
        }
        return new(Kind, key,
            Kind == CacheEventKind.Inserted ? default : Value<TValue>(OldValue),
            Kind == CacheEventKind.Deleted ? default : Value<TValue>(NewValue),
            Synthetic, Expired);
    }

    internal CacheValue<T> Value<T>(object? raw)
    {
        var value = Deserialize(raw);
        if (value is T typed)
        {
            return new(true, typed);
        }
        if (value == null && default(T) is null)
        {
            return new(true, default);
        }
        throw new InvalidCastException(
            $"Cannot read an event value of type {value?.GetType().FullName ?? "null"} as {typeof(T).FullName}.");
    }
}

internal sealed class EventBuffer(int capacity)
{
    private Channel<EncodedEvent>? _events = Channel.CreateBounded<EncodedEvent>(capacity);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Completion => _completion.Task;
    internal ChannelReader<EncodedEvent>? Reader => Volatile.Read(ref _events)?.Reader;

    internal void Offer(EncodedEvent entry)
    {
        if (Volatile.Read(ref _events) is { } events && !events.Writer.TryWrite(entry))
        {
            Stop(new IOException("Cache event buffer overflow. Resubscribe and rebuild dependent state."));
        }
    }

    internal void Stop(Exception? error = null)
    {
        if (error == null)
        {
            _completion.TrySetResult();
        }
        else
        {
            _completion.TrySetException(error);
        }
        // Drop the queue even when the application keeps a completed subscription.
        Interlocked.Exchange(ref _events, null)?.Writer.TryComplete();
    }
}
