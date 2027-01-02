/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections.Concurrent;

namespace Oracle.Coherence.Client.Topics;

// Serializes opens on an owner and operations on a child, independently of its siblings.
// Close cancels pending work before waiting for the active operation to leave the transport.
internal abstract class TopicResource(TopicResource? parent = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _close;

    protected async Task<TResult> RunAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(parent?.IsClosing == true, this);
        CancellationTokenSource linked;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_close != null, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        }
        using (linked)
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(IsClosing, this);
                return await operation(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            return new(_close ??= CloseAsync());
        }
    }

    internal bool IsClosing
    {
        get
        {
            lock (_sync)
            {
                if (_close != null) return true;
            }
            return parent?.IsClosing == true;
        }
    }

    private async Task CloseAsync()
    {
        // Publish the one close task before invoking any transport callbacks.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await CloseCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
                _stop.Dispose();
            }
        }
    }

    protected abstract ValueTask CloseCoreAsync();

    protected static async Task<T> CheckOpenAsync<T>(Task<T> pending, CancellationToken token)
        where T : IAsyncDisposable
    {
        var child = await pending.ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            await child.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        return child;
    }
}

internal sealed class TopicRegistry(ISessionTransport session) : TopicResource()
{
    private readonly ConcurrentDictionary<string, TopicResource> _topics = new(StringComparer.Ordinal);

    internal Task<INamedTopic<T>> GetAsync<T>(string name, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return RunAsync<INamedTopic<T>>(async ct =>
        {
            if (session is not ITopicSessionTransport provider)
            {
                throw new NotSupportedException("This provider does not support topics.");
            }
            if (_topics.TryGetValue(name, out var existing))
            {
                if (!existing.IsClosing)
                {
                    return existing as NamedTopic<T> ??
                        throw new InvalidOperationException($"Topic '{name}' is already open with another value type.");
                }
                await existing.DisposeAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            }
            var remote = await CheckOpenAsync(provider.OpenTopicAsync(name, ct), ct).ConfigureAwait(false);
            var topic = new NamedTopic<T>(this, name, remote, t => _topics.TryRemove(new(name, t)));
            _topics[name] = topic;
            return topic;
        }, token);
    }

    protected override ValueTask CloseCoreAsync() =>
        new(Task.WhenAll(_topics.Values.Select(t => t.DisposeAsync().AsTask())));
}

internal sealed class NamedTopic<T>(TopicRegistry registry, string name, ITopicTransport remote, Action<TopicResource> remove)
    : TopicResource(registry), INamedTopic<T>
{
    private readonly ConcurrentDictionary<TopicResource, byte> _children = new();

    public string Name => name;

    public Task<ITopicPublisher<T>> CreatePublisherAsync(CancellationToken cancellationToken = default) =>
        RunAsync<ITopicPublisher<T>>(async ct =>
        {
            var publisher = new Publisher(this,
                await CheckOpenAsync(remote.OpenPublisherAsync(ct), ct).ConfigureAwait(false), Release);
            _children.TryAdd(publisher, 0);
            return publisher;
        }, cancellationToken);

    public Task<ITopicSubscriber<T>> CreateSubscriberAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        return RunAsync<ITopicSubscriber<T>>(async ct =>
        {
            var subscriber = new Subscriber(this, group,
                await CheckOpenAsync(remote.OpenSubscriberAsync(group, ct), ct).ConfigureAwait(false), Release);
            _children.TryAdd(subscriber, 0);
            return subscriber;
        }, cancellationToken);
    }

    private void Release(TopicResource child) => _children.TryRemove(child, out _);

    protected override async ValueTask CloseCoreAsync()
    {
        try
        {
            try
            {
                await Task.WhenAll(_children.Keys.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
            }
            finally
            {
                await remote.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            remove(this);
        }
    }

    private abstract class Child(NamedTopic<T> owner, IAsyncDisposable transport, Action<TopicResource> release) : TopicResource(owner)
    {
        protected override async ValueTask CloseCoreAsync()
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                release(this);
            }
        }
    }

    private sealed class Publisher(NamedTopic<T> owner, IPublisherTransport transport, Action<TopicResource> release)
        : Child(owner, transport, release), ITopicPublisher<T>
    {
        public Task<TopicPublishResult> PublishAsync(T value, int channel = 0, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            return RunAsync(ct => transport.PublishAsync(channel, value, ct), cancellationToken);
        }
    }

    private sealed class Subscriber(NamedTopic<T> owner, string group, ISubscriberTransport transport, Action<TopicResource> release)
        : Child(owner, transport, release), ITopicSubscriber<T>
    {
        private bool _invalidCursor;
        public string Group => group;

        // A reply can advance the remote cursor even when local value conversion fails.
        // Don't let a later commit skip an element the caller could not process.
        private void CheckCursor()
        {
            if (_invalidCursor)
            {
                throw new InvalidOperationException("A delivery could not be read. Dispose and reopen the subscriber.");
            }
        }

        private Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token) =>
            RunAsync(ct =>
            {
                CheckCursor();
                return transport.CommitAsync(delivery, ct);
            }, token);

        public Task<IReadOnlyList<TopicElement<T>>> ReceiveAsync(int limit = 1, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 65_536);
            return RunAsync<IReadOnlyList<TopicElement<T>>>(async ct =>
            {
                CheckCursor();
                var rows = await transport.ReceiveAsync(limit, ct).ConfigureAwait(false);
                if (rows.Count > limit)
                {
                    _invalidCursor = true;
                    throw new InvalidDataException("The server exceeded the requested delivery count.");
                }
                var result = new TopicElement<T>[rows.Count];
                for (int i = 0; i < rows.Count; ++i)
                {
                    var row = rows[i];
                    if (row.Value is not T value)
                    {
                        _invalidCursor = true;
                        throw new InvalidCastException($"The delivered value is not a non-null {typeof(T)}.");
                    }
                    result[i] = new TopicElement<T>(value, row.Channel, row.Position,
                        token => CommitAsync(row, token));
                }
                return result;
            }, cancellationToken);
        }
    }
}
