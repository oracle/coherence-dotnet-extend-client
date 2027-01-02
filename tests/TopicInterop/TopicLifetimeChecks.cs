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
        await CheckRecoveryAsync();
        await CheckControlsAsync();
        await CheckTimestampSeekAsync();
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

    private static async Task CheckControlsAsync()
    {
        var first = new Probe { SupportsSeek = true, SupportsTimestampSeek = true };
        var next = new Probe();
        var queue = new Queue<Probe>([first, next]);
        await using var session = new CoherenceSession(new Session(() => Task.FromResult<ITopicTransport>(queue.Dequeue())));
        var options = new TopicSubscriberOptions { Group = "group", Mode = TopicSubscriberMode.Full };
        await using var reader = await session.OpenRecoveringSubscriberAsync<long>("positions", options, 1);
        var delivery = (await reader.ReceiveFromChannelAsync(1)).Single();
        Check(reader.Mode == TopicSubscriberMode.Full && await reader.CanSeekAsync(1), "Missing seek capability");
        Check(await reader.CanSeekByTimestampAsync(1), "Missing timestamp capability");
        first.Owned = [0];
        Check(!await reader.CanSeekByTimestampAsync(1), "Advertised timestamp seek after ownership loss");
        await Reject<InvalidOperationException>(() => reader.SeekAsync(1, DateTimeOffset.UnixEpoch));
        Check(!await reader.CanSeekAsync(1), "Seek was advertised after ownership loss");
        await Reject<InvalidOperationException>(() => reader.SeekAsync(1, delivery.Position));
        await Reject<InvalidOperationException>(() => reader.ReceiveFromChannelAsync(1));
        first.Owned = [0, 1];
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Reject<OperationCanceledException>(() => reader.SeekAsync(1, delivery.Position, cancellation.Token));
        Check(first.Seeks == 0, "Dispatched an ineligible seek");
        first.Disconnect();
        var replacement = (await reader.ReceiveFromChannelAsync(1)).Single();
        Check(reader.RecoveryCount == 1 && next.Mode == TopicSubscriberMode.Full && !await reader.CanSeekAsync(1),
            "Recovery retained an old capability or changed subscriber protocol");
        await Reject<NotSupportedException>(() => reader.SeekAsync(1, replacement.Position));
        Check(next.Seeks == 0, "Seek was sent to a replacement without support");
        next.SupportsSeek = true;
        Check(!await reader.CanSeekByTimestampAsync(1), "New binding inherited timestamp support");
        await Reject<NotSupportedException>(() => reader.SeekAsync(1, DateTimeOffset.UnixEpoch));
        next.LoseSeek = true;
        await Reject<UncertainTopicOperationException>(() => reader.SeekAsync(1, replacement.Position));
        await Reject<InvalidOperationException>(() => replacement.CommitAsync());
        await Reject<InvalidOperationException>(() => reader.ReceiveAsync());
        Check(next.Seeks == 1 && !await reader.CanSeekAsync(1), "Replayed a seek or reused an uncertain cursor");
        var inconsistent = new Probe { SupportsSeek = true, Committed = new TopicPosition(1, 0) };
        queue.Enqueue(inconsistent);
        await using var check = await session.OpenRecoveringSubscriberAsync<long>("inconsistent", options, 1);
        var error = await Reject<UncertainTopicOperationException>(() => check.SeekAsync(1, new TopicPosition(1, -1)));
        Check(error.InnerException is InvalidDataException && inconsistent.Seeks == 1 && !await check.CanSeekAsync(1),
            "An acknowledged rewind left committed progress ahead of the cursor");
        Console.WriteLine("Verified per-binding seek capability, ownership, cancellation and lost seek confirmation.");
    }

    private static async Task CheckTimestampSeekAsync()
    {
        var probe = new Probe { SupportsSeek = true, SupportsTimestampSeek = true };
        await using var session = new CoherenceSession(new Session(() => Task.FromResult<ITopicTransport>(probe)));
        var options = new TopicSubscriberOptions { Group = "group", Mode = TopicSubscriberMode.Full };
        await using var reader = await session.OpenRecoveringSubscriberAsync<long>("clock", options, 1);
        var time = DateTimeOffset.UnixEpoch.AddDays(1);
        var earlier = time.AddTicks(-1);
        var tail = new TopicPosition(3, 2);
        Check(await reader.SeekAsync(1, time) == null, "Empty channel had a seek result");
        probe.Tail = tail;
        await Reject<InvalidDataException>(() => reader.SeekAsync(1, time));
        probe.Peek = new TopicDelivery(1, tail, 1L);
        await Reject<InvalidDataException>(() => reader.SeekAsync(1, time));
        probe.Peek = new TopicDelivery(0, tail, 1L) { Timestamp = time };
        await Reject<InvalidDataException>(() => reader.SeekAsync(1, time));
        probe.Peek = new TopicDelivery(1, tail, 1L) { Timestamp = time };
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Reject<OperationCanceledException>(() => reader.SeekAsync(1, earlier, cancellation.Token));
        Check(probe.Seeks == 0 && await reader.CanSeekByTimestampAsync(1), "Preflight moved or retired the cursor");

        var receipt = (await reader.ReceiveFromChannelAsync(1)).Single();
        var unaffected = (await reader.ReceiveFromChannelAsync(0)).Single();
        Check(await reader.SeekAsync(1, time) == tail && probe.Seeks == 1 && probe.SoughtTime == null,
            "Tail equality sent a timestamp seek or repeated the request");
        Check((await receipt.CommitAsync()).Status == TopicCommitStatus.Rejected, "Old receipt committed past seek");
        probe.CanCommit = unaffected.Position;
        Check((await unaffected.CommitAsync()).Status == TopicCommitStatus.Committed, "Lost a separate channel receipt");
        Check(await reader.SeekAsync(1, time.AddDays(1)) == tail && probe.Seeks == 2 && probe.SoughtTime == null,
            "Future timestamp skipped the observed tail");
        await reader.SeekAsync(1, earlier);
        Check(probe.SoughtTime == earlier && probe.Seeks == 3, "Lost precision or repeated a timestamp seek");
        probe.LoseSeek = true;
        await Reject<UncertainTopicOperationException>(() => reader.SeekAsync(1, earlier));
        Check(probe.Seeks == 4 && reader.RecoveryCount == 0 && !await reader.CanSeekByTimestampAsync(1),
            "Replayed an uncertain timestamp seek or retained its cursor");
        await Reject<InvalidOperationException>(() => reader.ReceiveAsync());
        var lost = new Probe
        {
            SupportsSeek = true, SupportsTimestampSeek = true, Tail = tail, Peek = probe.Peek, MissingPosition = true
        };
        await using var other = new CoherenceSession(new Session(() => Task.FromResult<ITopicTransport>(lost)));
        await using var reader2 = await other.OpenRecoveringSubscriberAsync<long>("clock", options, 1);
        var error = await Reject<UncertainTopicOperationException>(() => reader2.SeekAsync(1, earlier));
        Check(error.InnerException is InvalidDataException && lost.Seeks == 1 && !await reader2.CanSeekAsync(1),
            "Treated a missing reply position after a populated tail as an empty channel");
        Console.WriteLine("Verified timestamp preflight, stale receipts, capability changes and lost confirmation.");
    }

    private static async Task CheckRecoveryAsync()
    {
        var first = new Probe();
        var second = new Probe();
        var gone = new Probe { Groups = ["Group"] };
        var queue = new Queue<Probe>([first, second, gone]);
        await using var client = new CoherenceSession(new Session(() => Task.FromResult<ITopicTransport>(queue.Dequeue())));
        await Reject<ArgumentException>(() => client.OpenRecoveringSubscriberAsync<long>("test", new TopicSubscriberOptions(), 1));
        await Reject<ArgumentOutOfRangeException>(() => client.OpenRecoveringSubscriberAsync<long>("test", "group", 0));
        int[] channels = [1];
        await using var auto = await client.OpenRecoveringSubscriberAsync<long>("test",
            new TopicSubscriberOptions { Group = "group", Channels = channels }, 1);
        channels[0] = 0;
        var old = (await auto.ReceiveAsync()).Single();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        first.DropOnReceive = true;
        await Reject<OperationCanceledException>(() => auto.ReceiveAsync(1, cancel.Token));
        await Reject<ArgumentOutOfRangeException>(() => auto.ReceiveAsync(0));
        Check(first.IsActive && auto.RecoveryCount == 0, "Invalid request caused a reconnect");
        var row = (await auto.ReceiveAsync()).Single();
        Check(row.Value == 1 && auto.RecoveryCount == 1 && second.Selection.SequenceEqual([1]),
            "Failed to rejoin after losing the receive reply");
        await Reject<ObjectDisposedException>(() => old.CommitAsync());
        await Reject<ObjectDisposedException>(() => old.IsCommittedAsync());
        await using var observer = await client.OpenRecoveringSubscriberAsync<long>("test", "group", 3);
        second.Disconnect();
        await Reject<IOException>(() => auto.ReceiveAsync());
        Check(queue.Count == 1 && auto.RecoveryCount == 1, "Reconnect crossed its budget");
        await Reject<InvalidOperationException>(() => observer.ReceiveAsync());
        await Reject<IOException>(() => observer.ReceiveAsync());
        Check(gone.Opens == 0 && observer.RecoveryCount == 0, "Recovered into another group");

        // Disposal during rejoin must also close a late reader.
        var original = new Probe();
        var next = new Probe { OpenReply = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        queue.Enqueue(original);
        queue.Enqueue(next);
        var pending = await client.OpenRecoveringSubscriberAsync<long>("late", "group", 1);
        original.Disconnect();
        var receiving = pending.ReceiveAsync();
        await next.Started.Task;
        var closing = pending.DisposeAsync().AsTask();
        await next.Cancelled.Task;
        next.OpenReply.SetResult(next);
        await Reject<OperationCanceledException>(() => receiving);
        await closing;
        Check(next.Closes == 1 && pending.RecoveryCount == 0, "Disposed reader leaked a late replacement");
        await Reject<ObjectDisposedException>(() => pending.ReceiveAsync());
        Console.WriteLine("Verified bounded rejoin, missing group, stale progress and disposal during reconnect.");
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
        public bool IsDisconnected { get; private set; }
        internal bool DropOnReceive;
        internal string[] Groups = ["group"];
        internal int[] Selection = [];
        internal int Opens;
        internal TaskCompletionSource<ISubscriberTransport>? OpenReply;
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Disconnect()
        {
            IsActive = false;
            IsDisconnected = true;
        }

        public Task<int> GetChannelCountAsync(CancellationToken token) => Task.FromResult(2);
        public Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(Groups);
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
        public async Task<ISubscriberTransport> OpenSubscriberAsync(string? group, int[] channels, TopicSubscriberMode mode, CancellationToken token)
        {
            ++Opens;
            Selection = channels;
            Mode = mode;
            if (OpenReply == null) return this;
            using var registration = token.Register(() => Cancelled.TrySetResult());
            Started.SetResult();
            return await OpenReply.Task;
        }

        internal TopicSubscriberMode Mode;
        internal int[] Owned = [0, 1];
        internal TopicPosition? Committed;
        public Task<IReadOnlyDictionary<int, TopicPosition>> GetLastCommittedAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<int, TopicPosition>>(Committed == null
                ? new Dictionary<int, TopicPosition>() : new Dictionary<int, TopicPosition> { [1] = Committed });

        internal bool LoseSeek;
        internal int Seeks;
        public bool SupportsSeek { get; set; }
        public bool SupportsTimestampSeek { get; set; }
        internal TopicPosition? Tail;
        internal TopicDelivery? Peek;
        internal DateTimeOffset? SoughtTime;
        internal TopicPosition? CanCommit;
        internal bool MissingPosition;
        public Task<IReadOnlyDictionary<int, TopicPosition>> GetTailsAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyDictionary<int, TopicPosition>>(Tail == null
                ? new Dictionary<int, TopicPosition>() : new Dictionary<int, TopicPosition> { [1] = Tail });
        }

        public Task<TopicDelivery?> PeekAsync(int channel, TopicPosition position, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(channel == 1 && position == Tail, "Peek did not target the observed channel tail");
            return Task.FromResult(Peek);
        }

        public Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<int>>(Owned);

        public Task<TopicPosition?> SeekAsync(int channel, DateTimeOffset timestamp, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(channel == 1, "Timestamp seek targeted the wrong channel");
            SoughtTime = timestamp;
            ++Seeks;
            if (LoseSeek) throw new UncertainTopicOperationException("seek", new IOException("Lost confirmation"));
            return Task.FromResult<TopicPosition?>(MissingPosition ? null : new TopicPosition(3, 1));
        }

        public Task<TopicPosition> SeekAsync(int channel, TopicPosition position, CancellationToken token)
        {
            ++Seeks;
            if (LoseSeek) throw new UncertainTopicOperationException("seek", new IOException("Lost confirmation"));
            return Task.FromResult(position);
        }

        public Task<IReadOnlyList<TopicDelivery>> ReceiveFromChannelAsync(int channel, int limit, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TopicDelivery>>([new(channel, new TopicPosition(1, _offset++), 42L)]);

        public Task<IReadOnlyList<TopicDelivery>> ReceiveAsync(int limit, CancellationToken token)
        {
            if (DropOnReceive)
            {
                Disconnect();
                throw new IOException("Lost reply");
            }
            object value = _offset == 0 ? 1L : "invalid";
            return Task.FromResult<IReadOnlyList<TopicDelivery>>([new(1, new(1, _offset++), value)]);
        }

        public Task<bool> IsCommittedAsync(TopicDelivery delivery, CancellationToken token) => Task.FromResult(false);

        public Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token) =>
            delivery.Position == CanCommit
                ? Task.FromResult(new TopicCommitResult(TopicCommitStatus.Committed))
                : throw new InvalidDataException("Unexpected commit");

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
