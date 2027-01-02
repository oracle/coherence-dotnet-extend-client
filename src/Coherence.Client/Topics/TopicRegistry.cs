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

    protected Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken token) =>
        RunAsync(async ct =>
        {
            await operation(ct).ConfigureAwait(false);
            return true;
        }, token);

    protected async Task<TResult> RunAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(parent?.IsRetired == true, this);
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
                ObjectDisposedException.ThrowIf(IsRetired, this);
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

    // An early destroy notification can retire a topic before the service
    // confirms the request. A concurrent lookup must not cancel that reply.
    internal async Task FinishRetirementAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        _gate.Release();
        await DisposeAsync().AsTask().WaitAsync(token).ConfigureAwait(false);
    }

    internal virtual bool IsRetired
    {
        get
        {
            lock (_sync)
            {
                if (_close != null) return true;
            }
            return parent?.IsRetired == true;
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
            // Cleanup must drain the active operation even after cancellation.
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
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
                if (!existing.IsRetired)
                {
                    return existing as NamedTopic<T> ??
                        throw new InvalidOperationException($"Topic '{name}' is already open with another value type.");
                }
                await existing.FinishRetirementAsync(ct).ConfigureAwait(false);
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
    public bool IsActive => !IsRetired;
    internal override bool IsRetired => base.IsRetired || !remote.IsActive;

    public Task<int> GetChannelCountAsync(CancellationToken cancellationToken = default) =>
        RunAsync(remote.GetChannelCountAsync, cancellationToken);

    public Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken cancellationToken = default) =>
        RunAsync(remote.GetSubscriberGroupsAsync, cancellationToken);

    public Task EnsureSubscriberGroupAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        return RunAsync(ct => remote.EnsureSubscriberGroupAsync(group, ct), cancellationToken);
    }

    public Task<long> GetRemainingMessagesAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        return RunAsync(ct => remote.GetRemainingMessagesAsync(group, ct), cancellationToken);
    }

    public Task DestroySubscriberGroupAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        return RunAsync(async ct =>
        {
            // Block new subscribers until deletion completes. An old receipt must
            // never advance progress after this group is created again.
            await Task.WhenAll(_children.Keys.OfType<Subscriber>().Where(s => s.Group == group)
                .Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await remote.DestroySubscriberGroupAsync(group, ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task DestroyAsync(CancellationToken cancellationToken = default)
    {
        Task? retiring = null;
        try
        {
            await RunAsync(async ct =>
            {
                await CloseChildrenAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                try
                {
                    await remote.DestroyAsync(ct).ConfigureAwait(false);
                }
                catch (UncertainTopicOperationException)
                {
                    retiring = DisposeAsync().AsTask();
                    throw;
                }
                // Mark the handle closed before releasing the operation gate.
                // Cleanup itself needs the same gate, so await it outside.
                retiring = DisposeAsync().AsTask();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (UncertainTopicOperationException error) when (retiring != null)
        {
            try { await retiring.ConfigureAwait(false); }
            catch (Exception cleanup) { error.Data["CleanupFailure"] = cleanup; }
            throw;
        }
        await retiring!.ConfigureAwait(false);
    }

    private Task CloseChildrenAsync() =>
        Task.WhenAll(_children.Keys.Select(c => c.DisposeAsync().AsTask()));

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
        return OpenSubscriberAsync(group, [], cancellationToken);
    }

    public Task<ITopicSubscriber<T>> CreateSubscriberAsync(TopicSubscriberOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Group != null) ArgumentException.ThrowIfNullOrWhiteSpace(options.Group);
        cancellationToken.ThrowIfCancellationRequested();
        var channels = options.Channels?.ToArray() ?? [];
        if (options.Channels != null && channels.Length == 0)
        {
            throw new ArgumentException("Specify at least one channel or omit Channels.", nameof(options));
        }
        Array.Sort(channels);
        for (var i = 0; i < channels.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(channels[i], nameof(options));
            if (i > 0 && channels[i - 1] == channels[i])
            {
                throw new ArgumentException("Each channel must be distinct.", nameof(options));
            }
        }
        return OpenSubscriberAsync(options.Group, channels, cancellationToken);
    }

    private Task<ITopicSubscriber<T>> OpenSubscriberAsync(string? group, int[] channels, CancellationToken token)
    {
        return RunAsync<ITopicSubscriber<T>>(async ct =>
        {
            if (channels.Length > 0)
            {
                var count = await remote.GetChannelCountAsync(ct).ConfigureAwait(false);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channels[^1], count, nameof(channels));
            }
            var subscriber = new Subscriber(this, group, channels,
                await CheckOpenAsync(remote.OpenSubscriberAsync(group, channels, ct), ct).ConfigureAwait(false), Release);
            _children.TryAdd(subscriber, 0);
            return subscriber;
        }, token);
    }

    private void Release(TopicResource child) => _children.TryRemove(child, out _);

    protected override async ValueTask CloseCoreAsync()
    {
        try
        {
            try
            {
                await CloseChildrenAsync().ConfigureAwait(false);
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

    private sealed class Subscriber(NamedTopic<T> owner, string? group, int[] channels,
        ISubscriberTransport transport, Action<TopicResource> release)
        : Child(owner, transport, release), ITopicSubscriber<T>, ISubscriberConnection
    {
        private bool _invalidCursor;
        public string? Group => group;
        public bool IsDisconnected => !_invalidCursor && transport.IsDisconnected;

        private bool Allows(int channel) =>
            channel >= 0 && (channels.Length == 0 || Array.BinarySearch(channels, channel) >= 0);

        public Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken cancellationToken = default) =>
            RunAsync<IReadOnlyList<int>>(async ct =>
            {
                var owned = await transport.GetOwnedChannelsAsync(ct).ConfigureAwait(false);
                if (owned.Any(channel => !Allows(channel)) || owned.Distinct().Count() != owned.Count)
                {
                    throw new InvalidDataException("Invalid subscriber channel assignment.");
                }
                return owned;
            }, cancellationToken);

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
                    if (!Allows(row.Channel))
                    {
                        _invalidCursor = true;
                        throw new InvalidDataException("The server delivered an unrequested channel.");
                    }
                    if (row.Value is not T value)
                    {
                        _invalidCursor = true;
                        throw new InvalidCastException($"The delivered value is not a non-null {typeof(T)}.");
                    }
                    result[i] = new TopicElement<T>(value, row.Channel, row.Position,
                        token => CommitAsync(row, token),
                        token => RunAsync(t => transport.IsCommittedAsync(row, t), token));
                }
                return result;
            }, cancellationToken);
        }
    }
}
