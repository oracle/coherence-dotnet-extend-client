/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Topics;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Util.Daemon.QueueProcessor.Service.Peer.Initiator;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net.Messaging;
using Tangosol.Util;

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
        Console.WriteLine("Verified Extend topic generations, PageElement framing, protocol rejection and interrupted dispatch.");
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
