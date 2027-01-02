/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Topics;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Util.Daemon.QueueProcessor.Service.Peer.Initiator;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net.Messaging;
using Tangosol.Util;

namespace TopicInterop;

internal static class ExtendTopicChecks
{
    internal static void Run()
    {
        var receiver = new TopicReceiver();
        var initial = receiver.Current;
        Event(receiver, [10, 0x41, 1, 12, 0x56, 0x41, 2, 0, 1, 0x40]);
        Check(initial.Owner(1) == receiver.Current.Owner(1), "Initial assignment lost an owned receipt");
        Event(receiver, [10, 0x41, 1, 12, 0x56, 0x41, 1, 1, 0x40]);
        Check(receiver.Current.Owner(0) == null, "Retained an unassigned channel");
        receiver.Assign([0, 1]);
        Check(initial.Owner(0) != receiver.Current.Owner(0), "Reassignment revived a lost receipt");
        Check(initial.Owner(1) == receiver.Current.Owner(1), "Reassignment invalidated a retained channel");
        foreach (byte ordinal in new byte[] { 2, 8 }) // ChannelsLost and connector Disconnected
        {
            var previous = receiver.Current;
            Event(receiver, [10, 0x41, ordinal, 0x40]);
            receiver.Assign([0, 1]);
            receiver.CheckOpen();
            Check(previous.Owner(1) != receiver.Current.Owner(1), "Disconnect revived a delivery");
        }
        Event(receiver, [0x40]); // GroupDestroyed is ordinal 0 and may be omitted.
        Throws<InvalidOperationException>(receiver.CheckOpen);

        // Raw PageElement: a POF Int64 followed by the channel, page, offset and timestamp.
        byte[] bytes = [18, 0x41, 3, 21, 0x42, 42, 4, 1, 7, 3, 9];
        var row = TopicWire.Decode(new Binary(bytes), new SimplePofContext(), initial);
        Check(row.Value is 42L && row.Channel == 1 && row.Receipt == initial, "PageElement value or receipt changed");
        Check(row.Timestamp == DateTimeOffset.FromUnixTimeMilliseconds(9), "Missing PageElement timestamp");
        using (var stream = new MemoryStream())
        using (var output = new DataWriter(stream))
        {
            output.WritePackedInt64(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() + 1);
            var invalid = new Binary([.. bytes[..6], (byte)(3 + stream.Length), 1, 7, 3, .. stream.ToArray()]);
            Throws<InvalidDataException>(() => TopicWire.Decode(invalid, new SimplePofContext(), initial));
        }
        foreach (int index in new[] { 0, 1, 2, 6, 7, 8, 9, 10 })
        {
            var malformed = (byte[])bytes.Clone();
            malformed[index] = 0x40; // packed -1
            Throws<InvalidDataException>(() => TopicWire.Decode(new Binary(malformed), new SimplePofContext(), initial));
        }

        var rejection = new ConnectionException("connection rejected")
        {
            InnerException = new PortableException("unsupported protocol: NamedTopicProtocol")
        };
        Check(ExtendTopic.Unsupported(new ConnectionException("connection failed", rejection)),
            "Lost the nested protocol rejection");
        Check(!ExtendTopic.Unsupported(new ConnectionException("connection rejected")),
            "A generic connection failure is not a capability verdict");
        DispatchChecks();
        ControlChecks();
        PublishChecks();
        SubscriberChecks();
        FullSubscriberChecks();
        CursorFailureChecks();
        SubscriberDisconnectChecks();
        Console.WriteLine("Verified Extend topic generations, PageElement framing, protocol rejection, dispatch, lifecycle, full results and subscriber controls.");
    }

    private sealed class Peer : TcpInitiator
    {
        internal Action<IRequest> OnPost { get; set; } = null!;
        internal int Posts { get; private set; }

        public override void Post(IMessage message)
        {
            ++Posts;
            OnPost((IRequest)message);
        }
    }

    private sealed class TestChannel : Channel
    {
        public override void Close() => IsOpen = false;
    }

    // Drive the real request registry, dispatch boundary and reply paths.
    private static void DispatchChecks()
    {
        var peer = new Peer();
        var receiver = new TopicReceiver();
        var channel = new TestChannel
        {
            Id = 1,
            Receiver = receiver,
            Connection = new Connection { ConnectionManager = peer, IsOpen = true },
            IsOpen = true
        };

        void Send(int id, CancellationToken token = default) =>
            TopicRequest.SendAsync(channel, id, null, r => (long)r.Result, token,
                id switch { 7 => "publish", 17 => "commit", _ => null }).WaitAsync(TimeSpan.FromSeconds(3))
                .GetAwaiter().GetResult();

        Throws<OperationCanceledException>(() => Send(7, new CancellationToken(true)));
        Throws<OperationCanceledException>(() => Send(26, new CancellationToken(true)));
        Check(peer.Posts == 0 && channel.IsOpen, "Pre-cancellation dispatched or closed a channel");
        receiver.CheckOpen();
        using var cancellation = new CancellationTokenSource();
        peer.OnPost = _ => cancellation.Cancel();
        Throws<UncertainTopicOperationException>(() => Send(7, cancellation.Token));
        peer.OnPost = _ => throw new IOException("Lost connection after possible partial send");
        Throws<UncertainTopicOperationException>(() => Send(17));
        peer.OnPost = request => channel.Receive(new TopicReply
        {
            Channel = channel, RequestId = request.Id, IsFailure = true, Result = new InvalidDataException("Rejected")
        });
        Throws<InvalidDataException>(() => Send(7));
        peer.OnPost = request => channel.Receive(new TopicReply
        {
            Channel = channel, RequestId = request.Id, Result = "malformed"
        });
        Throws<UncertainTopicOperationException>(() => Send(17));
        Check(peer.Posts == 4, "Topic mutations must never be replayed");
        using var lostReceive = new CancellationTokenSource();
        peer.OnPost = _ => lostReceive.Cancel();
        Throws<OperationCanceledException>(() => Send(26, lostReceive.Token));
        Throws<InvalidOperationException>(receiver.CheckOpen);
        Check(!channel.IsOpen && peer.Posts == 5, "Interrupted receive must retire its subscriber");
    }

    private sealed class Harness
    {
        internal Peer Peer { get; } = new();
        internal TopicReceiver Receiver { get; }
        internal TestChannel Topic { get; }
        internal TestChannel Service { get; }
        internal TopicControls Controls { get; }

        internal Harness(int[]? anonymous = null)
        {
            Receiver = new TopicReceiver(anonymous);
            var connection = new Connection { ConnectionManager = Peer, IsOpen = true };
            Service = new TestChannel { Id = 1, Connection = connection, IsOpen = true };
            Topic = new TestChannel
            {
                Id = 2, Connection = connection, Serializer = new SimplePofContext(), Receiver = Receiver, IsOpen = true
            };
            Controls = new TopicControls("orders", Service, Topic, Receiver);
        }

        internal void Expect(IChannel channel, int requestId, object? result, Action? beforeReply = null,
            Action<IPofReader>? fields = null)
        {
            Peer.OnPost = request =>
            {
                Check(request.Channel == channel && request.TypeId == requestId, "Incorrect topic request routing");
                if (fields != null || requestId is 1 or 2 or 3 or 6)
                {
                    // Independent POF field numbers distinguish the topic name
                    // on the service from the group on the accepted topic.
                    using var stream = new MemoryStream();
                    using var output = new DataWriter(stream);
                    new Codec().Encode(channel, request, output);
                    stream.Position = 0;
                    using var input = new DataReader(stream);
                    var reader = new PofStreamReader.UserTypeReader(input, TopicWire.Instance,
                        input.ReadPackedInt32(), input.ReadPackedInt32());
                    if (fields != null)
                    {
                        fields(reader);
                    }
                    else
                    {
                        Check(channel == Service ? reader.ReadString(1) == "orders" : reader.ReadString(10) == "reader",
                            "Incorrect topic or subscriber group on the wire");
                    }
                }
                beforeReply?.Invoke();
                ((Channel)channel).Receive(new TopicReply
                {
                    Channel = channel, RequestId = request.Id, Result = result
                });
            };
        }
    }

    private static void Wait(Task operation) => operation.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

    private static void ControlChecks()
    {
        var h = new Harness();
        Check(h.Controls.IsActive, "An open topic must report active");
        h.Expect(h.Service, 1, 2);
        Check(h.Controls.GetChannelCountAsync(default).GetAwaiter().GetResult() == 2, "Missing channel count");
        h.Expect(h.Service, 1, 0);
        Throws<InvalidDataException>(() => Wait(h.Controls.GetChannelCountAsync(default)));
        h.Expect(h.Service, 6, new[] { new TopicWire.Group("beta", 0), new TopicWire.Group("alpha", 0) });
        Check(h.Controls.GetSubscriberGroupsAsync(default).GetAwaiter().GetResult().SequenceEqual(["alpha", "beta"]),
            "Incorrect durable subscriber groups");
        h.Expect(h.Service, 6, new[] { new TopicWire.Group("reader", 0), new TopicWire.Group("1", 7) });
        Check(h.Controls.GetSubscriberGroupsAsync(default).GetAwaiter().GetResult().SequenceEqual(["reader"]),
            "An anonymous reader leaked into the durable group list");
        h.Expect(h.Service, 6, new[] { new TopicWire.Group("reader", 0), new TopicWire.Group("reader", 0) });
        Throws<InvalidDataException>(() => Wait(h.Controls.GetSubscriberGroupsAsync(default)));
        h.Expect(h.Topic, 2, null);
        Wait(h.Controls.EnsureSubscriberGroupAsync("reader", default));
        h.Expect(h.Topic, 1, int.MaxValue);
        Check(h.Controls.GetRemainingMessagesAsync("reader", default).GetAwaiter().GetResult() == int.MaxValue,
            "The remaining message count was truncated");
        h.Expect(h.Topic, 1, -1);
        Throws<InvalidDataException>(() => Wait(h.Controls.GetRemainingMessagesAsync("reader", default)));
        h.Expect(h.Topic, 3, null);
        Wait(h.Controls.DestroySubscriberGroupAsync("reader", default));

        // Request 3 has different meanings on the two protocols. Java can
        // destroy the named channel before replying on the service channel.
        h.Expect(h.Service, 3, true, () =>
        {
            h.Receiver.OnMessage(new TopicEvent(4));
            h.Topic.Close();
        });
        Wait(h.Controls.DestroyAsync(default));
        Throws<InvalidOperationException>(() => Wait(h.Controls.DestroyAsync(default)));
        Check(h.Peer.Posts == 10, "Stale destruction reached the service");

        h = new Harness();
        h.Receiver.OnMessage(new TopicEvent(4));
        Check(!h.Controls.IsActive, "A remote destroy must retire the topic before its channel closes");
        Throws<InvalidOperationException>(() => Wait(h.Controls.DestroySubscriberGroupAsync("reader", default)));
        Throws<InvalidOperationException>(() => Wait(h.Controls.DestroyAsync(default)));
        Check(h.Peer.Posts == 0, "Peer destruction allowed a stale group or topic operation");

        h = new Harness();
        Throws<OperationCanceledException>(() => Wait(h.Controls.DestroyAsync(new CancellationToken(true))));
        h.Peer.OnPost = _ => throw new IOException("Lost group confirmation");
        Throws<UncertainTopicOperationException>(() => Wait(h.Controls.EnsureSubscriberGroupAsync("reader", default)));
        Throws<UncertainTopicOperationException>(() => Wait(h.Controls.DestroySubscriberGroupAsync("reader", default)));
        Throws<IOException>(() => Wait(h.Controls.GetRemainingMessagesAsync("reader", default)));
        h.Expect(h.Service, 3, false);
        Throws<UncertainTopicOperationException>(() => Wait(h.Controls.DestroyAsync(default)));
        Throws<InvalidOperationException>(() => Wait(h.Controls.DestroyAsync(default)));
        Check(h.Peer.Posts == 4, "Group or topic request was replayed");

        h = new Harness();
        using var lost = new CancellationTokenSource();
        h.Peer.OnPost = _ =>
        {
            h.Receiver.OnMessage(new TopicEvent(4));
            lost.Cancel();
        };
        Throws<UncertainTopicOperationException>(() => Wait(h.Controls.DestroyAsync(lost.Token)));
        Check(h.Peer.Posts == 1, "A destroy event cannot confirm or replay a lost service reply");
    }

    private static void SubscriberChecks()
    {
        var h = new Harness();
        const string uri = "channel:42#NamedTopicProtocol";
        object[] Reply(string name, long member) => [uri, new TopicWire.Subscriber(42), new TopicWire.Group(name, member)];
        h.Expect(h.Service, 12, Reply("1", 22), fields: reader =>
        {
            Check(reader.ReadString(1) == "orders" && reader.ReadBoolean(12) && reader.ReadString(13) == null &&
                reader.ReadInt32Array(14).SequenceEqual([1, 3]), "Anonymous subscription channel selection changed");
        });
        Wait(h.Controls.EnsureSubscriberAsync(null, [1, 3], TopicSubscriberMode.Simple, default));
        h.Expect(h.Service, 12, Reply("reader", 0), fields: reader =>
        {
            Check(reader.ReadString(13) == "reader" && reader.ReadInt32Array(14) == null,
                "Named automatic subscription must omit channel selection");
        });
        Wait(h.Controls.EnsureSubscriberAsync("reader", [], TopicSubscriberMode.Simple, default));
        h.Expect(h.Service, 12, Reply("reader", 0));
        Throws<InvalidDataException>(() => Wait(h.Controls.EnsureSubscriberAsync(null, [], TopicSubscriberMode.Simple, default)));
        h.Expect(h.Service, 12, Reply("reader", 22));
        Throws<InvalidDataException>(() => Wait(h.Controls.EnsureSubscriberAsync("reader", [1], TopicSubscriberMode.Simple, default)));

        var subscriber = new ExtendTopic.Subscriber(h.Topic, h.Receiver);
        h.Expect(h.Topic, 13, new[] { 0, 1 });
        var owned = subscriber.GetOwnedChannelsAsync(default).GetAwaiter().GetResult();
        Check(owned.SequenceEqual([0, 1]), "Missing named subscriber assignment");
        var position = new TopicPosition(9007199254740993L, 7);
        var delivery = new TopicDelivery(1, position, 42L, h.Receiver.Current);
        foreach (bool expected in new[] { false, true })
        {
            h.Expect(h.Topic, 19, expected, fields: reader =>
                Check(reader.ReadInt32(10) == 1 && position.Equals(reader.ReadObject(11)),
                    "Commit query lost channel or page precision"));
            Check(subscriber.IsCommittedAsync(delivery, default).GetAwaiter().GetResult() == expected,
                "Commit query lost the Boolean reply");
        }
        h.Expect(h.Topic, 19, 0);
        Throws<InvalidDataException>(() => Wait(subscriber.IsCommittedAsync(delivery, default)));
        h.Expect(h.Topic, 13, new[] { 0 });
        Wait(subscriber.GetOwnedChannelsAsync(default));
        h.Expect(h.Topic, 13, new[] { 0, 1 });
        Wait(subscriber.GetOwnedChannelsAsync(default));
        var posts = h.Peer.Posts;
        Check(subscriber.CommitAsync(delivery, default).GetAwaiter().GetResult().Status == TopicCommitStatus.Rejected &&
            h.Peer.Posts == posts, "A regained channel revived a stale delivery");

        h = new Harness([1]);
        var anonymous = new ExtendTopic.Subscriber(h.Topic, h.Receiver);
        h.Expect(h.Topic, 13, Array.Empty<int>());
        Check(anonymous.GetOwnedChannelsAsync(default).GetAwaiter().GetResult().SequenceEqual([1]),
            "Anonymous ownership must reflect the selected channel");
        delivery = new TopicDelivery(1, position, 42L, h.Receiver.Current);
        h.Expect(h.Topic, 13, Array.Empty<int>(), () =>
            h.Expect(h.Topic, 17, new object[] { new TopicWire.Committed(1, position, "Committed"), position }));
        Check(anonymous.CommitAsync(delivery, default).GetAwaiter().GetResult().Status == TopicCommitStatus.Committed &&
            h.Peer.Posts == 3, "An empty connector assignment revoked an anonymous receipt");
        h.Expect(h.Topic, 13, new[] { 0 });
        Throws<InvalidDataException>(() => Wait(anonymous.GetOwnedChannelsAsync(default)));
    }

    private static void FullSubscriberChecks()
    {
        var h = new Harness();
        object[] info = ["channel:42#NamedTopicProtocol", new TopicWire.Subscriber(42), new TopicWire.Group("reader", 0)];
        h.Expect(h.Service, 9, info, fields: r =>
        {
            Check(r.ReadString(1) == "orders" && r.ReadBoolean(12) && r.ReadString(13) == "reader" &&
                r.ReadInt32Array(14).SequenceEqual([1]), "Full subscriber configuration changed");
        });
        Wait(h.Controls.EnsureSubscriberAsync("reader", [1], TopicSubscriberMode.Full, default));

        var position = new TopicPosition(7, 3);
        var boundary = new TopicPosition(7, -1);
        object[] heads = [boundary, boundary];
        var simple = new ExtendTopic.Subscriber(h.Topic, h.Receiver);
        Check(!simple.SupportsSeek && !simple.SupportsTimestampSeek, "Protocol v1 alone cannot grant seek");
        Throws<NotSupportedException>(() => Wait(simple.SeekAsync(1, DateTimeOffset.UnixEpoch, default)));
        Throws<NotSupportedException>(() => Wait(simple.SeekAsync(1, position, default)));
        Throws<NotSupportedException>(() => Wait(simple.ReceiveFromChannelAsync(1, 1, default)));

        var sub = new ExtendTopic.Subscriber(h.Topic, h.Receiver, TopicSubscriberMode.Full);
        h.Expect(h.Topic, 10, new object[] { 23L, 42L, heads }, () =>
            h.Expect(h.Topic, 11, true, fields: r => Check(r.ReadInt64(11) == 23L, "Wrong subscription ID")));
        Wait(sub.InitializeAsync(false, default));
        Check(sub.SupportsSeek && sub.SupportsTimestampSeek, "Initialized full subscriber cannot seek");
        h.Expect(h.Topic, 13, new[] { 1 });
        Wait(sub.GetOwnedChannelsAsync(default));

        h.Expect(h.Topic, 24, null, fields: r => Check(!r.ReadBoolean(10), "Heartbeat is unacknowledged"));
        Wait(sub.HeartbeatAsync(default));
        h.Expect(h.Topic, 20, new Hashtable { [1] = position, [0] = new TopicPosition(-1, int.MaxValue) });
        Check(sub.GetLastCommittedAsync(default).GetAwaiter().GetResult().Single().Value == position,
            "Committed positions included a sentinel");
        h.Expect(h.Topic, 22, new Hashtable());
        Check(sub.GetHeadsAsync([], default).GetAwaiter().GetResult().Count == 0, "Unexpected empty topic heads");
        h.Expect(h.Topic, 22, new Hashtable { [1] = position }, () =>
            h.Expect(h.Topic, 21, new Hashtable { [1] = boundary }, fields: r =>
                Check(r.ReadInt32Array(10).SequenceEqual([1]), "Requested a head on an empty channel")));
        Check(sub.GetHeadsAsync([0, 1], default).GetAwaiter().GetResult()[1] == boundary, "Missing head boundary");
        h.Expect(h.Topic, 22, new Hashtable { [1] = boundary });
        Check(sub.GetTailsAsync(default).GetAwaiter().GetResult().Count == 0, "Empty page was returned as a tail");
        h.Expect(h.Topic, 22, new Hashtable { [1] = new TopicPosition(7, -2) });
        Throws<InvalidDataException>(() => Wait(sub.GetTailsAsync(default)));
        h.Expect(h.Topic, 20, null);
        Throws<InvalidDataException>(() => Wait(sub.GetLastCommittedAsync(default)));

        var binary = new Binary([18, 0x41, 3, 21, 0x42, 42, 4, 1, 7, 3, 9]);
        h.Expect(h.Topic, 16, new TopicWire.PageElement(binary), fields: r =>
            Check(r.ReadInt32(10) == 1 && position.Equals(r.ReadObject(11)), "Wrong peek target"));
        Check(sub.PeekAsync(1, position, default).GetAwaiter().GetResult() is { Value: 42L, Receipt: null },
            "Peek was delivered with a commit receipt");
        h.Expect(h.Topic, 16, new TopicWire.PageElement(binary));
        Throws<InvalidDataException>(() => Wait(sub.PeekAsync(0, position, default)));
        h.Expect(h.Topic, 14, new TopicWire.Received([binary], "Success"), fields: r =>
            Check(r.ReadInt32(10) == 1 && r.ReadInt32(11) == 2, "Wrong receive channel or limit"));
        Check(sub.ReceiveFromChannelAsync(1, 2, default).GetAwaiter().GetResult().Single()
            is { Value: 42L, Receipt: not null }, "Channel receive did not deliver a receipt");
        h.Expect(h.Topic, 14, new TopicWire.Received([binary], "Exhausted"));
        Check(sub.ReceiveFromChannelAsync(1, 2, default).GetAwaiter().GetResult().Single()
            is { Value: 42L, Receipt: not null }, "Dropped the last delivery from a sealed page");
        h.Expect(h.Topic, 23, new Hashtable { [1] = new TopicWire.SeekResult(position, boundary) }, fields: r =>
            Check(boundary.Equals(r.ReadDictionary(11, null)[1]), "Wrong seek target"));
        Check(sub.SeekAsync(1, boundary, default).GetAwaiter().GetResult() == boundary, "Head seek changed");

        var instant = DateTimeOffset.UnixEpoch.AddTicks(-1).ToOffset(TimeSpan.FromMinutes(330));
        h.Expect(h.Topic, 23, new Hashtable { [1] = new TopicWire.SeekResult(position, boundary) }, fields: r =>
        {
            Check(r.ReadDictionary(11, null) == null, "Position field was included in a timestamp seek");
            Check(r.ReadDictionary(12, null)[1] is TopicWire.Instant(-1, 999999900),
                "Java Instant must preserve UTC seconds and subsecond precision");
        });
        Check(sub.SeekAsync(1, instant, default).GetAwaiter().GetResult() == boundary, "Wrong timestamp seek result");
        var predecessor = new TopicPosition(-1, int.MaxValue);
        h.Expect(h.Topic, 23, new Hashtable { [1] = new TopicWire.SeekResult(new TopicPosition(0, 0), predecessor) });
        Check(sub.SeekAsync(1, instant, default).GetAwaiter().GetResult() == predecessor,
            "Page-zero timestamp seek lost its explicit predecessor");
        h.Expect(h.Topic, 23, new Hashtable());
        Check(sub.SeekAsync(1, DateTimeOffset.UnixEpoch, default).GetAwaiter().GetResult() == null,
            "Empty channel invented a position");

        int posts = h.Peer.Posts;
        Event(h.Receiver, [10, 0x41, 8, 0x40]);
        h.Receiver.Assign([1]);
        Throws<InvalidOperationException>(() => Wait(sub.SeekAsync(1, position, default)));
        Throws<InvalidOperationException>(() => Wait(sub.SeekAsync(1, instant, default)));
        Throws<InvalidOperationException>(() => Wait(sub.ReceiveFromChannelAsync(1, 1, default)));
        Check(h.Peer.Posts == posts, "A replacement owner reused the previous allocation");

        h = new Harness();
        sub = new ExtendTopic.Subscriber(h.Topic, h.Receiver, TopicSubscriberMode.Full);
        h.Expect(h.Topic, 10, new object[] { 0L, 0L, heads });
        Throws<InvalidDataException>(() => Wait(sub.InitializeAsync(false, default)));
        Check(!sub.SupportsSeek, "A zero named subscription ID permitted seek");
    }

    private static void CursorFailureChecks()
    {
        var position = new TopicPosition(7, 3);
        var result = new TopicWire.SeekResult(new TopicPosition(7, 4), position);
        foreach (string operation in new[] { "receive", "position", "timestamp" })
        {
            foreach (string fault in new[] { "canceled", "lost", "missing", "malformed", "partial", "invalid predecessor" })
            {
                if (operation == "receive" && fault is "partial" or "invalid predecessor") continue;
                var h = new Harness([1]);
                var sub = new ExtendTopic.Subscriber(h.Topic, h.Receiver, TopicSubscriberMode.Full);
                h.Expect(h.Topic, 10, new object[] { 0L, 0L, new object[] { position, position } });
                Wait(sub.InitializeAsync(true, default));
                h.Expect(h.Topic, 13, Array.Empty<int>());
                Wait(sub.GetOwnedChannelsAsync(default));
                using var cancellation = new CancellationTokenSource();
                bool seek = operation != "receive";
                Task Dispatch(CancellationToken token) => operation switch
                {
                    "timestamp" => sub.SeekAsync(1, DateTimeOffset.UnixEpoch, token),
                    "position" => sub.SeekAsync(1, position, token),
                    _ => sub.ReceiveFromChannelAsync(1, 2, token)
                };
                Throws<OperationCanceledException>(() => Wait(Dispatch(new CancellationToken(true))));
                Check(h.Peer.Posts == 2 && sub.SupportsSeek, "Anonymous initialization or pre-cancel moved the cursor");

                if (fault == "canceled")
                {
                    h.Peer.OnPost = _ => cancellation.Cancel();
                }
                else if (fault == "partial")
                {
                    h.Peer.OnPost = request => h.Topic.Receive(new TopicReply
                    {
                        Channel = h.Topic, RequestId = request.Id, IsFailure = true,
                        Result = new Tangosol.Net.RequestIncompleteException("Partial seek failure")
                    });
                }
                else
                {
                    object? response = fault switch
                    {
                        "missing" => null,
                        "invalid predecessor" => new Hashtable
                        {
                            [1] = new TopicWire.SeekResult(position, new TopicPosition(-1, int.MaxValue))
                        },
                        "malformed" when seek => new Hashtable { [0] = result },
                        "malformed" => new TopicWire.Received([], "UnknownSubscriber"),
                        _ when seek => new Hashtable { [1] = result },
                        _ => new TopicWire.Received([], "Exhausted")
                    };
                    h.Expect(h.Topic, seek ? 23 : 14, response, () =>
                    {
                        if (fault == "lost")
                        {
                            Event(h.Receiver, [10, 0x41, 8, 0x40]);
                            h.Receiver.Assign([1]);
                        }
                    });
                }
                if (seek) Throws<UncertainTopicOperationException>(() => Wait(Dispatch(cancellation.Token)));
                else if (fault == "canceled") Throws<OperationCanceledException>(() => Wait(Dispatch(cancellation.Token)));
                else Throws<InvalidDataException>(() => Wait(Dispatch(cancellation.Token)));
                Check(h.Peer.Posts == 3 && !h.Topic.IsOpen && !sub.SupportsSeek && !sub.IsDisconnected,
                    "A failed cursor operation was replayed or left a reusable reader");
            }
        }
    }

    private static void SubscriberDisconnectChecks()
    {
        var h = new Harness();
        var subscriber = new ExtendTopic.Subscriber(h.Topic, h.Receiver);
        Event(h.Receiver, [10, 0x41, 8, 0x40]);
        Check(!subscriber.IsDisconnected, "Connector disconnect is not a physical transport failure");
        ((Connection)h.Topic.Connection).IsOpen = false;
        h.Receiver.OnChannelClosed(h.Topic);
        Wait(subscriber.DisposeAsync().AsTask());
        Check(subscriber.IsDisconnected, "Cleanup erased the original connection loss");

        foreach (var disposition in new[] { "disposed", "group destroyed", "cursor fault", "peer closed" })
        {
            h = new Harness();
            subscriber = new ExtendTopic.Subscriber(h.Topic, h.Receiver);
            switch (disposition)
            {
                case "disposed":
                    Wait(subscriber.DisposeAsync().AsTask());
                    break;
                case "group destroyed":
                    Event(h.Receiver, [0x40]);
                    break;
                case "cursor fault":
                    h.Expect(h.Topic, 26, "malformed");
                    Throws<InvalidDataException>(() => Wait(subscriber.ReceiveAsync(1, default)));
                    break;
                case "peer closed":
                    h.Receiver.OnChannelClosed(h.Topic);
                    break;
            }
            ((Connection)h.Topic.Connection).IsOpen = false;
            Check(!subscriber.IsDisconnected, $"Later connection loss made '{disposition}' recoverable");
        }
    }

    private static void PublishChecks()
    {
        var h = new Harness();
        var publisher = new ExtendTopic.Publisher(h.Topic, h.Receiver, 4096, 2);
        TopicPublishResult Offer(int accepted, ILongArray? results, string status)
        {
            h.Expect(h.Topic, 7, new TopicWire.Published(1, accepted, results, null, status));
            return publisher.PublishAsync(1, 42L, default).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }

        var full = Offer(0, new LongSortedList(), "TopicFull");
        Check(full is { Status: TopicPublishStatus.Full, Position: null, Channel: 1 }, "Missing full indication");
        var position = new TopicPosition(7, 9);
        var statuses = new LongSortedList { [0] = new TopicWire.PublisherStatus(1, position) };
        foreach (var status in new[] { "TopicFull", "Retry" })
        {
            // The only element was accepted, even if this fills the topic
            // or seals a page. A second send would duplicate the value.
            var published = Offer(1, statuses, status);
            Check(published.Status == TopicPublishStatus.Published && published.Position == position,
                "Lost a confirmed publication");
        }
        Throws<UncertainTopicOperationException>(() => Offer(0, statuses, "TopicFull"));
        Throws<UncertainTopicOperationException>(() => Offer(1, null, "TopicFull"));
        Check(h.Peer.Posts == 5, "A topic offer was replayed");
    }

    private static void Event(TopicReceiver receiver, byte[] properties)
    {
        using var input = new DataReader(new MemoryStream(properties));
        var application = new SimplePofContext();
        var reader = new PofStreamReader.UserTypeReader(input, application, 25, 1);
        var message = new TopicEvent(25);
        message.ReadExternal(reader);
        Check(reader.PofContext == application, "Protocol POF context leaked into the application");
        receiver.OnMessage(message);
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static void Throws<T>(Action operation) where T : Exception
    {
        try
        {
            operation();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
