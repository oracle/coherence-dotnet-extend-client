/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Topics;

namespace TopicInterop;

internal static class TopicLifetimeChecks
{
    internal static async Task RunAsync()
    {
        // A provider that completes an open after cancellation must not orphan a resource.
        var pending = new TaskCompletionSource<ITopicTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new Probe();
        var session = new CoherenceSession(new Session(() => pending.Task));
        using var stop = new CancellationTokenSource();
        var opening = session.GetTopicAsync<long>("late", stop.Token);
        await stop.CancelAsync();
        pending.SetResult(late);
        await Reject<OperationCanceledException>(() => opening);
        Check(late.Closes == 1, "Cancelled open leaked its transport");
        await session.DisposeAsync();

        // Close while an offer is in flight and a second offer is waiting. Only the
        // first caller crossed the dispatch boundary. Neither request can be retried.
        var probe = new Probe();
        var owner = new Session(() => Task.FromResult<ITopicTransport>(probe));
        await using var active = new CoherenceSession(owner);
        var topic = await active.GetTopicAsync<long>("orders");
        var publisher = await topic.CreatePublisherAsync();
        var sent = publisher.PublishAsync(1);
        await probe.Started.Task;
        using var cancel = new CancellationTokenSource();
        var queued = publisher.PublishAsync(2, cancellationToken: cancel.Token);
        await cancel.CancelAsync();
        await Reject<OperationCanceledException>(() => queued);
        Check(!sent.IsCompleted, "Other caller interrupted an offer");
        var close = active.DisposeAsync().AsTask();
        await Reject<ObjectDisposedException>(() => publisher.PublishAsync(3));
        await Task.WhenAll(close, active.DisposeAsync().AsTask(), topic.DisposeAsync().AsTask());
        var error = await Reject<UncertainTopicOperationException>(() => sent);
        Check(error.InnerException is OperationCanceledException, "Lost the underlying cancellation");
        Check(probe.Offers == 1 && probe.Closes == 2 && owner.Closes == 1, "Replayed a send or closed twice");

        // A duplicate dispose must not release the next generation under the same name.
        await using var other = new CoherenceSession(new Session(() => Task.FromResult<ITopicTransport>(new Probe())));
        var first = await other.GetTopicAsync<long>("orders");
        await first.DisposeAsync();
        var next = await other.GetTopicAsync<string>("orders");
        await first.DisposeAsync();
        Check(ReferenceEquals(next, await other.GetTopicAsync<string>("orders")), "Stale close removed replacement");
        // A typed conversion error must not let a subsequent commit pass an unread value.
        await using var typed = await other.GetTopicAsync<long>("invalid");
        await using var reader = await typed.CreateSubscriberAsync("group");
        var good = (await reader.ReceiveAsync()).Single();
        await Reject<InvalidCastException>(() => reader.ReceiveAsync());
        await Reject<InvalidOperationException>(() => reader.ReceiveAsync());
        await Reject<InvalidOperationException>(() => good.CommitAsync());
        // A lost destroy reply is terminal even if the original binding still looks live.
        var original = new Probe();
        var successor = new Probe();
        var generations = new Queue<Probe>([original, successor]);
        await using var lifecycle = new CoherenceSession(new Session(
            () => Task.FromResult<ITopicTransport>(generations.Dequeue())));
        var uncertain = await lifecycle.GetTopicAsync<long>("destroy");
        await Reject<UncertainTopicOperationException>(() => uncertain.DestroyAsync());
        Check(!uncertain.IsActive && original.Closes == 1, "Uncertain destroy did not retire the topic");
        var live = await lifecycle.GetTopicAsync<long>("destroy");
        await Reject<ObjectDisposedException>(() => uncertain.DestroyAsync());
        Check(live.IsActive && original.Destroys == 1 && successor.Destroys == 0, "Replayed uncertain destroy");
        // A server's lifecycle event can precede the destroy response. A second
        // caller must wait for the reply before opening another generation.
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        successor.DestroyReply = reply;
        generations.Enqueue(new Probe());
        var deleting = live.DestroyAsync();
        Check(!live.IsActive && !deleting.IsCompleted, "Expected early retirement");
        var replacement = lifecycle.GetTopicAsync<long>("destroy");
        Check(!replacement.IsCompleted, "Reacquired before the service confirmed destruction");
        reply.SetResult();
        await deleting;
        Check((await replacement).IsActive, "Reacquisition interrupted the original destroy");
        Console.WriteLine("Verified cancellation, unreadable values and reacquisition after uncertain or early destroy.");
    }

    private static async Task<T> Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T error) { return error; }
        throw new InvalidDataException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private sealed class Session(Func<Task<ITopicTransport>> open) : ISessionTransport, ITopicSessionTransport
    {
        internal int Closes;
        public Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token) => throw new NotSupportedException();
        public Task<ITopicTransport> OpenTopicAsync(string name, CancellationToken token) => open();
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Probe : ITopicTransport, IPublisherTransport, ISubscriberTransport
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Closes;
        internal int Offers;
        internal int Destroys;
        internal TaskCompletionSource? DestroyReply;
        public bool IsActive { get; private set; } = true;
        public Task<int> GetChannelCountAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token) => throw new NotSupportedException();
        public Task EnsureSubscriberGroupAsync(string group, CancellationToken token) => throw new NotSupportedException();
        public Task DestroySubscriberGroupAsync(string group, CancellationToken token) => throw new NotSupportedException();
        public Task<long> GetRemainingMessagesAsync(string group, CancellationToken token) => throw new NotSupportedException();
        public Task DestroyAsync(CancellationToken token)
        {
            ++Destroys;
            if (DestroyReply != null)
            {
                IsActive = false;
                return DestroyReply.Task.WaitAsync(token);
            }
            throw new UncertainTopicOperationException("destroy", new IOException("Missing reply"));
        }

        private int _offset;
        public Task<IPublisherTransport> OpenPublisherAsync(CancellationToken token) =>
            Task.FromResult<IPublisherTransport>(this);
        public Task<ISubscriberTransport> OpenSubscriberAsync(string group, CancellationToken token) =>
            Task.FromResult<ISubscriberTransport>(this);

        public Task<IReadOnlyList<TopicDelivery>> ReceiveAsync(int limit, CancellationToken token)
        {
            object value = _offset == 0 ? 1L : "invalid";
            return Task.FromResult<IReadOnlyList<TopicDelivery>>([new(1, new(1, _offset++), value)]);
        }

        public Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token) =>
            throw new InvalidDataException("Unexpected commit");

        public async Task<TopicPublishResult> PublishAsync(int channel, object value, CancellationToken token)
        {
            Interlocked.Increment(ref Offers);
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException ex) { throw new UncertainTopicOperationException("publish", ex); }
            throw new InvalidOperationException();
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closes);
            return ValueTask.CompletedTask;
        }
    }
}
