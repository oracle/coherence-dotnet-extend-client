/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Events;

internal interface IEventSource
{
    CacheSubscriptions Events { get; }
}

internal interface ICacheEventTransport
{
    Task<IAsyncDisposable> ListenAsync(CacheListener listener, CancellationToken token);
}

// One instance per registration, never transferred to a replacement connection.
// Network callbacks only append encoded data or signal completion. They cannot wait
// for registration/removal, run a user continuation or block on a slow reader.
internal sealed class CacheListener(CancellationToken shutdown)
{
    private static long _nextId;
    private readonly Lock _gate = new();
    private readonly HashSet<EventBuffer> _subscribers = new();
    private bool _closed;

    internal long Id { get; } = Interlocked.Increment(ref _nextId);
    internal CancellationToken Shutdown => shutdown;

    internal bool TryAdd(EventBuffer subscriber)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }
            _subscribers.Add(subscriber);
            return true;
        }
    }

    internal bool RemoveLast(EventBuffer subscriber)
    {
        lock (_gate)
        {
            if (!_subscribers.Remove(subscriber))
            {
                return false;
            }
            subscriber.Stop();
            return _subscribers.Count == 0;
        }
    }

    internal void Publish(EncodedEvent entry)
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Offer(entry);
            }
        }
    }

    internal void Stop(Exception? error = null)
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var subscriber in _subscribers)
            {
                subscriber.Stop(error);
            }
        }
    }
}

// Serialize changes to registration ownership, never data operations or event delivery.
internal sealed partial class CacheSubscriptions(ICacheTransport transport, CancellationToken shutdown)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CacheListener? _listener;
    private IAsyncDisposable? _registration;
    private bool _closed;

    internal async Task<CacheSubscription<TKey, TValue>> SubscribeAsync<TKey, TValue>(
        int capacity, CancellationToken token) where TKey : notnull
    {
        var (buffer, _) = await OpenAsync(capacity, token).ConfigureAwait(false);
        return new(this, buffer);
    }

    private async Task<(EventBuffer, IAsyncDisposable)> OpenAsync(int capacity, CancellationToken token)
    {
        if (transport is not ICacheEventTransport provider)
        {
            throw new NotSupportedException("This provider does not support entry events.");
        }

        var buffer = new EventBuffer(capacity);
        var adding = AddAsync(buffer, provider, token);
        try
        {
            return (buffer, await adding.WaitAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Once sent, wait for the real add outcome before removing. Without
            // this ordering a late add can outlive its cancelled caller.
            _ = RemoveCancelledAsync(adding, buffer);
            throw;
        }
    }

    private async Task RemoveCancelledAsync(Task adding, EventBuffer buffer)
    {
        await adding.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (adding.IsCompletedSuccessfully)
        {
            await RemoveAsync(buffer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<IAsyncDisposable> AddAsync(EventBuffer buffer, ICacheEventTransport provider, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            shutdown.ThrowIfCancellationRequested();
            if (_registration is { } registration && _listener?.TryAdd(buffer) == true)
            {
                return registration;
            }
            // Any prior generation has stopped. Retire it before registering
            // again, including after a truncate on an otherwise live channel.
            await DetachAsync().ConfigureAwait(false);
            var listener = new CacheListener(shutdown);
            listener.TryAdd(buffer);
            // Either token cancels acquiring a connection. After dispatch only
            // session shutdown can abandon the acknowledgement on that connection.
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
            _registration = await provider.ListenAsync(listener, opening.Token).ConfigureAwait(false);
            _listener = listener;
            return _registration;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Cleanup must finish even when session shutdown has already cancelled a pending add.
    internal async Task RemoveAsync(EventBuffer buffer)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_listener?.RemoveLast(buffer) == true)
            {
                await DetachAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task CloseAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _closed = true;
            await DetachAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DetachAsync()
    {
        if (_registration != null)
        {
            _listener?.Stop();
            _listener = null;
            var registration = _registration;
            _registration = null;
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }
}
