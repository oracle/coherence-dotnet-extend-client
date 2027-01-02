/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Client.Topics;
using Oracle.Coherence.Pof;
using Request = Oracle.Coherence.Client.Grpc.Protocol.Topic.TopicServiceRequestType;
using Wire = Oracle.Coherence.Client.Grpc.Protocol.Topic;

namespace GrpcInterop;

// Exercise the real reader, writer, correlation and POF path with a deterministic duplex peer.
internal static class GrpcTopicChecks
{
    internal static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        await CheckControlsAsync(token);
        await CheckSubscribersAsync(token);
        await CheckFullSubscriberAsync(token);
        var publisher = new Peer(token);
        var subscriber = new Peer(token);
        var peers = new Queue<Peer>([publisher, subscriber]);
        var codec = new StandaloneCodec(PofContext.CreateBuilder().Build());
        await using var topic = new GrpcTopic("test", await new Peer(token).OpenAsync(token),
            ct => peers.Dequeue().OpenAsync(ct), codec);

        var position = new Wire.TopicPosition { Position = Any.Pack(new Wire.PagedPosition { Page = 7, Offset = 3 }) };
        var opening = topic.OpenPublisherAsync(token);
        publisher.Reply(await publisher.NextAsync(Request.EnsurePublisher),
            new Wire.EnsurePublisherResponse { ProxyId = 7, ChannelCount = 2, MaxBatchSize = 1024 });
        await using var offers = await opening;

        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = offers.PublishAsync(1, 42L, caller.Token);
            long id = await publisher.NextAsync(Request.Publish);
            await caller.CancelAsync();
            await CheckUncertain(pending, cancelled: true);
            publisher.Reply(id, new Wire.PublishResult { Channel = 1, Status = Wire.PublishStatus.TopicFull });
        }
        // An unrelated late reply must neither acknowledge the next offer nor trigger a replay.
        var malformed = offers.PublishAsync(1, 43L, token);
        publisher.Reply(await publisher.NextAsync(Request.Publish), new Wire.PublishResult { Channel = 0 });
        await CheckUncertain(malformed, cancelled: false);
        var full = offers.PublishAsync(1, 44L, token);
        publisher.Reply(await publisher.NextAsync(Request.Publish),
            new Wire.PublishResult { Channel = 1, Status = Wire.PublishStatus.TopicFull });
        Check((await full).Status == TopicPublishStatus.Full, "Missing full result.");

        var lastSlot = offers.PublishAsync(1, 45L, token);
        publisher.Reply(await publisher.NextAsync(Request.Publish), new Wire.PublishResult
        {
            Channel = 1, Status = Wire.PublishStatus.TopicFull, AcceptedCount = 1,
            ValueStatus = { new Wire.PublishedValueStatus { Position = position } }
        });
        Check((await lastSlot).Status == TopicPublishStatus.Published, "Lost the last accepted value.");

        var ambiguous = offers.PublishAsync(1, 46L, token);
        publisher.Reply(await publisher.NextAsync(Request.Publish), new Wire.PublishResult
        {
            Channel = 1, Status = Wire.PublishStatus.TopicFull, AcceptedCount = 1
        });
        await CheckUncertain(ambiguous, cancelled: false);

        var joining = topic.OpenSubscriberAsync("workers", [], TopicSubscriberMode.Simple, token);
        subscriber.Reply(await subscriber.NextAsync(Request.EnsureSimpleSubscriber),
            new Wire.EnsureSubscriberResponse
            {
                ProxyId = 7, SubscriberId = new Wire.SubscriberId { Id = 1 },
                GroupId = new Wire.SubscriberGroupId { Name = "workers" }
            });
        await using var group = await joining;
        var element = new Wire.TopicElement
        {
            Channel = 1, Position = position, Timestamp = new Timestamp { Seconds = 42, Nanos = 123_000_000 },
            Value = ByteString.CopyFrom(PofBinary.Wrap(codec.Serialize(123456789012345L)))
        };
        var channels = new CollectionOfInt32 { Values = { 1 } };
        var applied = new Wire.CommitResponse { Channel = 1, Position = position };
        async Task<TopicDelivery> Read()
        {
            var read = group.ReceiveAsync(1, token);
            subscriber.Reply(await subscriber.NextAsync(Request.SimpleReceive),
                new Wire.SimpleReceiveResponse { Values = { element } });
            var row = (await read).Single();
            Check(row.Channel == 1 && row.Value is 123456789012345L, "Invalid POF delivery.");
            Check(row.Timestamp == DateTimeOffset.FromUnixTimeMilliseconds(42123), "Lost the publication timestamp.");
            return row;
        }

        // A disconnect can leave TCP up and return the same numeric channel.
        var first = await Read();
        var address = new Wire.ChannelAndPosition { Channel = 1, Position = position };
        var before = group.IsCommittedAsync(first, token);
        subscriber.Reply(await subscriber.NextAsync(Request.IsPositionCommitted, address), new BoolValue());
        Check(!await before, "Reported progress before commit.");
        var stale = group.CommitAsync(first, token);
        long probe = await subscriber.NextAsync(Request.GetOwnedChannels);
        subscriber.Event(Wire.SubscriberEventType.SubscriberDisconnected);
        subscriber.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 1);
        subscriber.Reply(probe, channels);
        Check((await stale).Status == TopicCommitStatus.Rejected, "A stale commit was dispatched.");
        var after = group.IsCommittedAsync(first, token);
        subscriber.Reply(await subscriber.NextAsync(Request.IsPositionCommitted, address), new BoolValue { Value = true });
        Check(await after, "Could not read group progress after ownership changed.");
        Check((await group.CommitAsync(first, token)).Status == TopicCommitStatus.Rejected, "Receipt was revived.");

        // A retained channel remains valid. Losing it after dispatch changes how a late ACK is reported.
        var second = await Read();
        var racing = group.CommitAsync(second, token);
        probe = await subscriber.NextAsync(Request.GetOwnedChannels);
        subscriber.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 0, 1);
        subscriber.Reply(probe, channels);
        long commit = await subscriber.NextAsync(Request.CommitPosition);
        subscriber.Event(Wire.SubscriberEventType.SubscriberChannelsLost);
        subscriber.Reply(commit, applied);
        Check((await racing).Status == TopicCommitStatus.Unowned, "A late commit revived channel ownership.");

        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = group.CommitAsync(await Read(), caller.Token);
            subscriber.Reply(await subscriber.NextAsync(Request.GetOwnedChannels), channels);
            commit = await subscriber.NextAsync(Request.CommitPosition);
            await caller.CancelAsync();
            await CheckUncertain(pending, cancelled: true);
            subscriber.Reply(commit, applied);
        }
        var empty = group.CommitAsync(await Read(), token);
        subscriber.Reply(await subscriber.NextAsync(Request.GetOwnedChannels), channels);
        subscriber.Reply(await subscriber.NextAsync(Request.CommitPosition),
            new Wire.CommitResponse { Status = Wire.CommitResponseStatus.NothingToCommit });
        Check(await empty is { Status: TopicCommitStatus.NothingToCommit, Position: null }, "Invented commit progress.");

        foreach (var status in new[]
        {
            Wire.CommitResponseStatus.AlreadyCommitted, Wire.CommitResponseStatus.Rejected,
            Wire.CommitResponseStatus.Unowned, Wire.CommitResponseStatus.NothingToCommit
        })
        {
            var outcome = group.CommitAsync(await Read(), token);
            subscriber.Reply(await subscriber.NextAsync(Request.GetOwnedChannels), channels);
            subscriber.Reply(await subscriber.NextAsync(Request.CommitPosition),
                new Wire.CommitResponse { Status = status, Channel = 1, Position = position });
            var result = await outcome;
            Check(result.Status.ToString() == status.ToString() && result.Position == first.Position,
                $"Changed commit outcome {status}.");
        }
        var invalid = group.CommitAsync(await Read(), token);
        subscriber.Reply(await subscriber.NextAsync(Request.GetOwnedChannels), channels);
        subscriber.Reply(await subscriber.NextAsync(Request.CommitPosition),
            new Wire.CommitResponse { Channel = 0, Position = position });
        await CheckUncertain(invalid, cancelled: false);

        var overflow = group.ReceiveAsync(1, token);
        subscriber.Reply(await subscriber.NextAsync(Request.SimpleReceive),
            new Wire.SimpleReceiveResponse { Values = { element, element } });
        try
        {
            await overflow;
            throw new InvalidOperationException("Accepted an over-limit topic delivery.");
        }
        catch (InvalidDataException) { }
        try
        {
            await group.ReceiveAsync(1, token);
            throw new InvalidOperationException("Read from an invalidated cursor.");
        }
        catch (IOException) { }
        Check(!group.IsDisconnected, "Malformed receive was mistaken for transport loss.");
        Console.WriteLine("Verified gRPC topic ownership, lost replies, commit outcomes and receive limits.");
    }

    private static async Task CheckSubscribersAsync(CancellationToken token)
    {
        var owner = new Peer(token);
        var peers = new Queue<Peer>();
        var codec = new StandaloneCodec(PofContext.CreateBuilder().Build());
        await using var topic = new GrpcTopic("orders", await owner.OpenAsync(token),
            ct => peers.Dequeue().OpenAsync(ct), codec);

        async Task<ISubscriberTransport> Join(Peer peer, string? group, int[] channels, bool wrongGroup = false)
        {
            peers.Enqueue(peer);
            var opening = topic.OpenSubscriberAsync(group, channels, TopicSubscriberMode.Simple, token);
            if (group == null && channels.Length == 0)
            {
                owner.Reply(await owner.NextAsync(Request.GetChannelCount), new Int32Value { Value = 3 }, proxy: 0);
            }
            var expected = new Wire.EnsureSimpleSubscriberRequest
                { Topic = "orders", CompleteOnEmpty = true, Channels = { channels } };
            if (group != null) expected.SubscriberGroup = group;
            peer.Reply(await peer.NextAsync(Request.EnsureSimpleSubscriber, expected),
                new Wire.EnsureSubscriberResponse
                {
                    ProxyId = 7, SubscriberId = new Wire.SubscriberId { Id = 1 },
                    GroupId = new Wire.SubscriberGroupId
                        { Name = group ?? "3", Id = (group == null) != wrongGroup ? 123L : 0L }
                });
            return await opening;
        }

        var all = new Peer(token);
        await using var anonymous = await Join(all, null, []);
        Check(!anonymous.SupportsSeek && !anonymous.SupportsTimestampSeek, "Simple protocol negotiation advertised seek.");
        var allocation = anonymous.GetOwnedChannelsAsync(token);
        all.Reply(await all.NextAsync(Request.GetOwnedChannels), new CollectionOfInt32());
        Check(await allocation is [0, 1, 2], "Anonymous subscriber lost its channel range.");

        var selected = new Peer(token);
        await using var subset = await Join(selected, null, [1, 2]);
        var ownership = subset.GetOwnedChannelsAsync(token);
        selected.Reply(await selected.NextAsync(Request.GetOwnedChannels), new CollectionOfInt32());
        Check(await ownership is [1, 2], "Anonymous channel selection was ignored.");

        var durable = new Peer(token);
        await using var manual = await Join(durable, "workers", [1, 2]);
        var unassigned = manual.GetOwnedChannelsAsync(token);
        durable.Reply(await durable.NextAsync(Request.GetOwnedChannels), new CollectionOfInt32());
        Check(await unassigned is [], "An empty named-group allocation was overwritten.");
        var assigned = manual.GetOwnedChannelsAsync(token);
        durable.Reply(await durable.NextAsync(Request.GetOwnedChannels), new CollectionOfInt32 { Values = { 2, 1 } });
        Check(await assigned is [1, 2], "Owned channels were not ordered.");
        foreach (int[] invalid in new int[][] { [0], [-1], [1, 1] })
        {
            var query = manual.GetOwnedChannelsAsync(token);
            durable.Reply(await durable.NextAsync(Request.GetOwnedChannels), new CollectionOfInt32 { Values = { invalid } });
            await Reject<InvalidDataException>(query);
        }
        await Reject<InvalidDataException>(Join(new Peer(token), null, [1], wrongGroup: true));
        await Reject<InvalidDataException>(Join(new Peer(token), "workers", [], wrongGroup: true));

        // Transport loss survives passive disposal. Other terminal conditions do not opt into recovery.
        async Task Interrupt<T>(Action<Peer, CancellationTokenSource> interrupt, bool disconnected)
            where T : Exception
        {
            var peer = new Peer(token);
            await using var member = await Join(peer, "workers", []);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = member.ReceiveAsync(1, caller.Token);
            await peer.NextAsync(Request.SimpleReceive);
            interrupt(peer, caller);
            await Reject<T>(pending);
            Check(member.IsDisconnected == disconnected, "Incorrect subscriber termination classification.");
            await member.DisposeAsync();
            Check(member.IsDisconnected == disconnected, "Passive disposal changed the original failure.");
        }

        await Interrupt<EndOfStreamException>((peer, _) => peer.Disconnect(), true);
        await Interrupt<RpcException>((peer, _) => peer.Disconnect(
            new RpcException(new Status(StatusCode.Unavailable, "proxy disconnected"))), true);
        await Interrupt<OperationCanceledException>((_, caller) => caller.Cancel(), false);
        await Interrupt<IOException>((peer, _) => peer.Event(Wire.SubscriberEventType.SubscriberGroupDestroyed), false);
        await manual.DisposeAsync();
        Check(!manual.IsDisconnected, "Explicit disposal was mistaken for transport loss.");
        var active = await Join(new Peer(token), "workers", []);
        var count = topic.GetChannelCountAsync(token);
        await owner.NextAsync(Request.GetChannelCount);
        owner.Disconnect();
        await Reject<EndOfStreamException>(count);
        Check(active.IsDisconnected && !manual.IsDisconnected, "Lost topic stream revived a closed reader.");
        await active.DisposeAsync();
        Check(active.IsDisconnected, "Passive topic cleanup erased a binding loss.");
        Console.WriteLine("Verified gRPC group modes, manual channels and disconnect evidence.");
    }

    private static async Task CheckFullSubscriberAsync(CancellationToken token)
    {
        var peers = new Queue<Peer>();
        var codec = new StandaloneCodec(PofContext.CreateBuilder().Build());
        await using var topic = new GrpcTopic("orders", await new Peer(token).OpenAsync(token),
            ct => peers.Dequeue().OpenAsync(ct), codec);

        static Wire.TopicPosition At(long page, int offset) => new()
        {
            Position = Any.Pack(new Wire.PagedPosition { Page = page, Offset = offset })
        };

        var head = At(59, -1);
        var first = At(59, 0);
        var empty = At(-1, int.MaxValue);
        var position = new TopicPosition(59, 0);
        async Task<ISubscriberTransport> Open(Peer peer, bool anonymous = false, bool accepted = true)
        {
            peers.Enqueue(peer);
            var opening = topic.OpenSubscriberAsync(anonymous ? null : "workers", [1], TopicSubscriberMode.Full, token);
            var request = new Wire.EnsureSubscriberRequest { Topic = "orders", Channels = { 1 }, CompleteOnEmpty = true };
            if (!anonymous) request.SubscriberGroup = "workers";
            peer.Reply(await peer.NextAsync(Request.EnsureSubscriber, request), new Wire.EnsureSubscriberResponse
            {
                ProxyId = 7, SubscriberId = new Wire.SubscriberId { Id = 33 },
                GroupId = new Wire.SubscriberGroupId { Name = anonymous ? "3" : "workers", Id = anonymous ? 3 : 0 }
            });
            peer.Reply(await peer.NextAsync(Request.InitializeSubscription, new Wire.InitializeSubscriptionRequest()),
                new Wire.InitializeSubscriptionResponse
                {
                    SubscriptionId = anonymous ? 0 : 777, Timestamp = new Timestamp { Seconds = anonymous ? 0 : 1 },
                    Heads = { empty, head }
                });
            if (!anonymous)
            {
                peer.Reply(await peer.NextAsync(Request.EnsureSubscription,
                    new Wire.EnsureSubscriptionRequest { SubscriptionId = 777 }), new BoolValue { Value = accepted });
            }
            return await opening;
        }

        await Reject<InvalidOperationException>(Open(new Peer(token), accepted: false));
        var ephemeral = new Peer(token);
        await using var anonymous = await Open(ephemeral, anonymous: true);
        var heartbeat = anonymous.HeartbeatAsync(token);
        ephemeral.Reply(await ephemeral.NextAsync(Request.SubscriberHeartbeat, new BoolValue()), new Empty());
        await heartbeat;

        var peer = new Peer(token);
        await using var group = await Open(peer);
        Check(group.SupportsSeek && group.SupportsTimestampSeek, "An initialized full subscriber did not advertise seek.");
        var channels = new CollectionOfInt32 { Values = { 1 } };
        async Task Preflight()
        {
            var probe = group.GetOwnedChannelsAsync(token);
            peer.Reply(await peer.NextAsync(Request.GetOwnedChannels), channels);
            Check(await probe is [1], "Missing full subscriber assignment.");
        }

        await Preflight();
        var unused = group.GetHeadsAsync([1], token);
        peer.Reply(await peer.NextAsync(Request.GetTails), new Wire.MapOfChannelAndPosition());
        Check((await unused).Count == 0, "Queried a channel without pages.");
        var afterEmptyPoll = group.GetTailsAsync(token);
        peer.Reply(await peer.NextAsync(Request.GetTails), new Wire.MapOfChannelAndPosition { Positions = { [1] = head } });
        Check((await afterEmptyPoll).Count == 0, "A page without elements acquired a tail.");
        var invalidProgress = group.GetLastCommittedAsync(token);
        peer.Reply(await peer.NextAsync(Request.GetLastCommited),
            new Wire.MapOfChannelAndPosition { Positions = { [1] = head } });
        await Reject<InvalidDataException>(invalidProgress);
        var heads = group.GetHeadsAsync([1], token);
        peer.Reply(await peer.NextAsync(Request.GetTails), new Wire.MapOfChannelAndPosition { Positions = { [1] = first } });
        peer.Reply(await peer.NextAsync(Request.GetSubscriberHeads, channels),
            new Wire.MapOfChannelAndPosition { Positions = { [1] = head } });
        Check((await heads)[1] == new TopicPosition(59, -1), "Lost the boundary before the first element.");
        var progress = group.GetLastCommittedAsync(token);
        peer.Reply(await peer.NextAsync(Request.GetLastCommited), new Wire.MapOfChannelAndPosition
            { Positions = { [0] = empty, [1] = first } });
        Check(await progress is { Count: 1 } map && map[1] == position, "Invented progress for the null position.");
        var item = new Wire.TopicElement
        {
            Channel = 1, Position = first, Value = ByteString.CopyFrom(PofBinary.Wrap(codec.Serialize(100L))),
            Timestamp = new Timestamp { Seconds = 123, Nanos = 456_000_000 }
        };
        var peek = group.PeekAsync(1, position, token);
        peer.Reply(await peer.NextAsync(Request.PeekAtPosition, new Wire.ChannelAndPosition { Channel = 1, Position = first }), item);
        var published = DateTimeOffset.FromUnixTimeMilliseconds(123456);
        Check(await peek is { Value: 100L, Receipt: null } observed && observed.Timestamp == published,
            "Peek did not retain the timestamp or returned a committable receipt.");
        var invalidTime = group.PeekAsync(1, position, token);
        item.Timestamp.Nanos = 1_000_000_000;
        peer.Reply(await peer.NextAsync(Request.PeekAtPosition), item);
        await Reject<InvalidDataException>(invalidTime);

        // Java CE 26.10 PageElement, channel 1, page 59, offset 0, Int64 100.
        var row = ByteString.CopyFrom(Convert.FromHexString("1241041542A40109013B00B4D681D9DA68"));
        var receive = group.ReceiveFromChannelAsync(1, 1, token);
        peer.Reply(await peer.NextAsync(Request.Receive, new Wire.ReceiveRequest { Channel = 1, MaxMessages = 1 }),
            new Wire.ReceiveResponse { HeadPosition = empty, Values = { row } });
        Check(await receive is [{ Value: 100L, Receipt: not null } delivery] && delivery.Position == position,
            "Full receive lost the PageElement identity.");

        var request = new Wire.SeekRequest { ByPosition = new Wire.MapOfChannelAndPosition { Positions = { [1] = first } } };
        var result = new Wire.SeekResponse { Positions = { [1] = new Wire.SeekedPositions { Head = At(59, 1), SeekedTo = first } } };
        var seek = group.SeekAsync(1, position, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, request), result);
        Check(await seek == position, "Returned the resume head instead of the seek position.");

        // Preserve UTC offset conversion and all .NET ticks. Java chooses the first
        // publication strictly after the timestamp, including at exact boundaries.
        var instant = published.ToOffset(TimeSpan.FromMinutes(330)).AddTicks(1);
        var byTime = new Wire.SeekRequest
        {
            ByTimestamp = new Wire.MapOfChannelAndTimestamp
            {
                Timestamps = { [1] = new Timestamp { Seconds = 123, Nanos = 456_000_100 } }
            }
        };
        var byTimestamp = group.SeekAsync(1, instant, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, byTime), result);
        Check(await byTimestamp == position, "Timestamp seek lost the selected position.");
        var noPages = group.SeekAsync(1, instant, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, byTime), new Wire.SeekResponse());
        Check(await noPages == null, "Timestamp seek invented a position on an empty channel.");
        var beforeFirst = group.SeekAsync(1, instant, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, byTime), new Wire.SeekResponse
            { Positions = { [1] = new Wire.SeekedPositions { Head = At(0, 0), SeekedTo = empty } } });
        Check(await beforeFirst == new TopicPosition(-1, int.MaxValue), "Lost the predecessor of page zero.");
        var noPosition = group.SeekAsync(1, instant, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, byTime), new Wire.SeekResponse
            { Positions = { [1] = new Wire.SeekedPositions { Head = At(0, 0) } } });
        await CheckUncertain(noPosition, cancelled: false);
        var wrongChannel = group.SeekAsync(1, instant, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, byTime),
            new Wire.SeekResponse { Positions = { [0] = result.Positions[1] } });
        await CheckUncertain(wrongChannel, cancelled: false);

        await CheckPartialSeekAsync(false);
        await CheckPartialSeekAsync(true);

        async Task CheckPartialSeekAsync(bool nested)
        {
            var partial = group.SeekAsync(1, instant, token);
            long requestId = await peer.NextAsync(Request.SeekSubscriber, byTime);
            var failure = new ErrorMessage { Message = "Partial failure" };
            if (nested) peer.Reply(requestId, failure);
            else peer.Fail(requestId, failure);
            try
            {
                await partial;
                throw new InvalidDataException("Accepted a partial timestamp seek.");
            }
            catch (UncertainTopicOperationException error)
            {
                Check(error.InnerException is InvalidOperationException { Message: "Partial failure" },
                    "Lost the cause of the partial seek.");
            }
        }

        // Losing and regaining channel 1 between preflight and dispatch still fences the original request.
        peer.Event(Wire.SubscriberEventType.SubscriberDisconnected);
        peer.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 1);
        await peer.PingAsync(token);
        await Reject<InvalidOperationException>(group.SeekAsync(1, position, token));
        await Reject<InvalidOperationException>(group.SeekAsync(1, instant, token));
        await Preflight();
        var racing = group.SeekAsync(1, position, token);
        long id = await peer.NextAsync(Request.SeekSubscriber, request);
        peer.Event(Wire.SubscriberEventType.SubscriberChannelsLost);
        peer.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 1);
        peer.Reply(id, result);
        await CheckUncertain(racing, cancelled: false);

        await Preflight();
        var lost = group.SeekAsync(1, instant, token);
        long timestampId = await peer.NextAsync(Request.SeekSubscriber, byTime);
        peer.Event(Wire.SubscriberEventType.SubscriberDisconnected);
        peer.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 1);
        peer.Reply(timestampId, new Wire.SeekResponse());
        await CheckUncertain(lost, cancelled: false);

        await Preflight();
        using (var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var dispatched = group.SeekAsync(1, instant, interrupted.Token);
            long lateTimestamp = await peer.NextAsync(Request.SeekSubscriber, byTime);
            await interrupted.CancelAsync();
            await CheckUncertain(dispatched, cancelled: true);
            peer.Reply(lateTimestamp, result);
        }
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = group.SeekAsync(1, position, caller.Token);
        long late = await peer.NextAsync(Request.SeekSubscriber, request);
        await caller.CancelAsync();
        await CheckUncertain(pending, cancelled: true);
        peer.Reply(late, result);
        var malformed = group.SeekAsync(1, position, token);
        peer.Reply(await peer.NextAsync(Request.SeekSubscriber, request), new Wire.SeekResponse());
        await CheckUncertain(malformed, cancelled: false);

        var invalid = group.ReceiveFromChannelAsync(1, 1, token);
        peer.Reply(await peer.NextAsync(Request.Receive), new Wire.ReceiveResponse { HeadPosition = first, Values = { row, row } });
        await Reject<InvalidDataException>(invalid);
        Check(!group.SupportsSeek && !group.SupportsTimestampSeek, "A retired subscriber retained its seek capability.");
        Console.WriteLine("Verified gRPC full subscriber initialization, controls, delivery and seek ownership.");
    }

    private static async Task Reject<T>(Task operation) where T : Exception
    {
        try { await operation; }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }

    private static async Task CheckControlsAsync(CancellationToken token)
    {
        var codec = new StandaloneCodec(PofContext.CreateBuilder().Build());
        async Task<GrpcTopic> Open(Peer peer)
        {
            var stream = await peer.OpenAsync(token);
            var ensure = stream.TopicRequestAsync(Request.EnsureTopic, new Wire.EnsureTopicRequest { Topic = "orders" },
                value => value.Unpack<Int32Value>().Value, token);
            peer.Reply(await peer.NextAsync(Request.EnsureTopic), new Int32Value { Value = 7 });
            Check(await ensure == 7, "Incorrect topic proxy ID.");
            return new GrpcTopic("orders", stream, peer.OpenAsync, codec);
        }

        var owner = new Peer(token);
        await using var topic = await Open(owner);
        var name = new StringValue { Value = "orders" };
        var count = topic.GetChannelCountAsync(token);
        owner.Reply(await owner.NextAsync(Request.GetChannelCount, name), new Int32Value { Value = 2 }, proxy: 0);
        Check(await count == 2, "Incorrect channel count.");
        var group = new StringValue { Value = "workers" };
        var ensure = topic.EnsureSubscriberGroupAsync(group.Value, token);
        owner.Reply(await owner.NextAsync(Request.EnsureSubscriberGroup,
            new Wire.EnsureSubscriberGroupRequest { SubscriberGroup = group.Value }), new Empty());
        await ensure;

        var groups = topic.GetSubscriberGroupsAsync(token);
        owner.Reply(await owner.NextAsync(Request.GetSubscriberGroups, name),
            new CollectionOfStringValues { Values = { "workers", "analytics" } }, proxy: 0);
        Check(await groups is ["analytics", "workers"], "Incorrect durable group list.");
        var duplicate = topic.GetSubscriberGroupsAsync(token);
        owner.Reply(await owner.NextAsync(Request.GetSubscriberGroups),
            new CollectionOfStringValues { Values = { "workers", "workers" } }, proxy: 0);
        try
        {
            await duplicate;
            throw new InvalidOperationException("Accepted duplicate group identities.");
        }
        catch (InvalidDataException) { }

        var remaining = topic.GetRemainingMessagesAsync(group.Value, token);
        owner.Reply(await owner.NextAsync(Request.GetRemainingMessages,
            new Wire.GetRemainingMessagesRequest { SubscriberGroup = group.Value }), new Int32Value { Value = 19 });
        Check(await remaining == 19, "Incorrect remaining message count.");
        var invalid = topic.GetRemainingMessagesAsync(group.Value, token);
        owner.Reply(await owner.NextAsync(Request.GetRemainingMessages), new Int32Value { Value = -1 });
        try
        {
            await invalid;
            throw new InvalidOperationException("Accepted negative remaining count.");
        }
        catch (InvalidDataException) { }

        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = topic.DestroySubscriberGroupAsync(group.Value, caller.Token);
            long lost = await owner.NextAsync(Request.DestroySubscriberGroup, group);
            await caller.CancelAsync();
            await CheckUncertain(pending, cancelled: true);
            owner.Reply(lost, new Empty());
        }
        var recreate = topic.EnsureSubscriberGroupAsync(group.Value, token);
        owner.Complete(await owner.NextAsync(Request.EnsureSubscriberGroup));
        await recreate;

        var destroy = topic.DestroyAsync(token);
        long id = await owner.NextAsync(Request.DestroyTopic, new StringValue { Value = "orders" });
        owner.DestroyEvent();
        owner.Reply(id, new Empty(), proxy: 0);
        await destroy;
        Check(!topic.IsActive, "Confirmed destroy left the topic active.");
        await RejectStale(topic);

        var other = new Peer(token);
        await using var peer = await Open(other);
        other.DestroyEvent();
        // The destroy preflight drains the earlier event from the same stream.
        await RejectStale(peer);
        Check(!peer.IsActive, "Peer destroy left the topic active.");

        var wrongProxy = new Peer(token);
        await using var original = await Open(wrongProxy);
        var mismatched = original.DestroyAsync(token);
        wrongProxy.Reply(await wrongProxy.NextAsync(Request.DestroyTopic), new Empty(), proxy: 7);
        await CheckUncertain(mismatched, cancelled: false);
        await RejectStale(original);

        var last = new Peer(token);
        await using var uncertain = await Open(last);
        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = uncertain.DestroyAsync(caller.Token);
            long lost = await last.NextAsync(Request.DestroyTopic);
            last.DestroyEvent();
            await last.PingAsync(token);
            await caller.CancelAsync();
            await CheckUncertain(pending, cancelled: true);
            last.Reply(lost, new Empty(), proxy: 0);
        }
        Check(!uncertain.IsActive, "Uncertain destroy left the topic active.");
        await RejectStale(uncertain);

        async Task RejectStale(GrpcTopic instance)
        {
            try
            {
                await instance.DestroyAsync(token);
                throw new InvalidDataException("A stale handle destroyed a replacement topic.");
            }
            catch (InvalidOperationException) { }
        }
        Console.WriteLine("Verified gRPC topic groups, counts, early destruction and stale handles.");
    }

    private static async Task CheckUncertain(Task operation, bool cancelled)
    {
        try
        {
            await operation;
            throw new InvalidDataException("A dispatched operation succeeded without a valid confirmation.");
        }
        catch (UncertainTopicOperationException error) when (cancelled
            ? error.InnerException is OperationCanceledException
            : error.InnerException is InvalidDataException) { }
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidDataException(message);
    }

    private sealed class Peer(CancellationToken deadline) : ProxyService.ProxyServiceClient,
        IClientStreamWriter<ProxyRequest>, IAsyncStreamReader<ProxyResponse>
    {
        private readonly Channel<ProxyResponse> _responses = Channel.CreateUnbounded<ProxyResponse>();
        private readonly Channel<ProxyRequest> _requests = Channel.CreateUnbounded<ProxyRequest>();

        private GrpcConnection? _stream;
        internal Task PingAsync(CancellationToken token) => _stream!.PingAsync(token);

        internal async Task<GrpcConnection> OpenAsync(CancellationToken token) =>
            _stream = await GrpcConnection.ConnectAsync(this, new InitRequest
            {
                Protocol = "TopicService", ProtocolVersion = 1, SupportedProtocolVersion = 1,
                Format = "pof", Heartbeat = 60_000
            }, TimeSpan.FromSeconds(10), token);

        public override AsyncDuplexStreamingCall<ProxyRequest, ProxyResponse> subChannel(CallOptions options) =>
            new(this, this, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
                () => new Metadata(), () => _responses.Writer.TryComplete());

        public WriteOptions? WriteOptions { get; set; }
        public ProxyResponse Current { get; private set; } = null!;
        public Task CompleteAsync() => Task.CompletedTask;
        internal void Disconnect(Exception? error = null) => _responses.Writer.TryComplete(error);

        public async Task<bool> MoveNext(CancellationToken token)
        {
            if (!await _responses.Reader.WaitToReadAsync(token)) return false;
            Current = await _responses.Reader.ReadAsync(token);
            return true;
        }

        public Task WriteAsync(ProxyRequest request) => WriteAsync(request, deadline);

        public Task WriteAsync(ProxyRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Init != null)
            {
                _responses.Writer.TryWrite(new ProxyResponse
                    { Id = request.Id, Init = new InitResponse { ProtocolVersion = 1 } });
            }
            else if (request.Heartbeat != null)
            {
                _responses.Writer.TryWrite(new ProxyResponse { Id = request.Id, Heartbeat = request.Heartbeat });
            }
            else
            {
                _requests.Writer.TryWrite(request);
            }
            return Task.CompletedTask;
        }

        internal async Task<long> NextAsync(Request expected, IMessage? payload = null)
        {
            var request = await _requests.Reader.ReadAsync(deadline);
            var frame = request.Message.Unpack<Wire.TopicServiceRequest>();
            int id = expected is Request.EnsurePublisher or Request.EnsureSimpleSubscriber
                or Request.EnsureSubscriber or Request.EnsureTopic
                or Request.DestroyTopic or Request.GetChannelCount or Request.GetSubscriberGroups ? 0 : 7;
            Check(payload == null || Any.Pack(payload).Equals(frame.Message), $"Invalid payload for {expected}.");
            Check(frame.Type == expected && frame.ProxyId == id, $"Unexpected {frame.Type} for {frame.ProxyId}.");
            return request.Id;
        }

        internal void Event(Wire.SubscriberEventType type, params int[] channels) =>
            Respond(0, new Wire.SubscriberEvent { Type = type, Channels = { channels } }, Wire.ResponseType.Event);

        internal void DestroyEvent() =>
            Respond(0, new Wire.NamedTopicEvent { Type = Wire.TopicEventType.TopicDestroyed }, Wire.ResponseType.Event);

        internal void Reply(long id, IMessage message, int proxy = 7)
        {
            Respond(id, message, Wire.ResponseType.Message, proxy);
            Complete(id);
        }

        internal void Fail(long id, ErrorMessage error) =>
            _responses.Writer.TryWrite(new ProxyResponse { Id = id, Error = error });

        internal void Complete(long id) =>
            _responses.Writer.TryWrite(new ProxyResponse { Id = id, Complete = new Complete() });

        private void Respond(long id, IMessage message, Wire.ResponseType type, int proxy = 7) =>
            _responses.Writer.TryWrite(new ProxyResponse
            {
                Id = id, Message = Any.Pack(new Wire.TopicServiceResponse
                    { ProxyId = proxy, Type = type, Message = Any.Pack(message) })
            });
    }
}
