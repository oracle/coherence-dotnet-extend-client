/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Topics;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Messaging;
using Tangosol.Net.Messaging.Impl;

namespace Oracle.Coherence.Client.Extend;

internal sealed class TopicProtocol : Protocol
{
    internal static readonly TopicProtocol Service = new("TopicServiceProtocol");
    internal static readonly TopicProtocol Named = new("NamedTopicProtocol");

    private TopicProtocol(string name)
    {
        Name = name;
        CurrentVersion = SupportedVersion = 1;
    }

    protected override MessageFactory InstantiateMessageFactory(int version) => new Factory();

    private sealed class Factory : MessageFactory
    {
        public override IMessage CreateMessage(int type)
        {
            Message message = type switch
            {
                0 => new TopicReply(),
                4 or 6 or 25 => new TopicEvent(type),
                _ => throw new InvalidDataException($"Unknown topic message {type}.")
            };
            message.ImplVersion = Version;
            return message;
        }
    }
}

internal sealed class TopicRequest(int type, Action<IPofWriter>? fields) : Request
{
    // TopicService v1
    internal const int GetChannelCount = 1;
    internal const int DestroyTopic = 3;
    internal const int EnsureTopic = 5;
    internal const int GetSubscriberGroups = 6;
    internal const int EnsurePublisher = 8;
    internal const int EnsureSubscriber = 9;
    internal const int EnsureSimpleSubscriber = 12;

    // NamedTopic v1
    internal const int GetRemainingMessages = 1;
    internal const int EnsureSubscriberGroup = 2;
    internal const int DestroySubscriberGroup = 3;
    internal const int Publish = 7;
    internal const int InitializeSubscription = 10;
    internal const int EnsureSubscription = 11;
    internal const int GetOwnedChannels = 13;
    internal const int Receive = 14;
    internal const int Peek = 16;
    internal const int Commit = 17;
    internal const int IsCommitted = 19;
    internal const int GetLastCommitted = 20;
    internal const int GetHeads = 21;
    internal const int GetTails = 22;
    internal const int Seek = 23;
    internal const int Heartbeat = 24;
    internal const int SimpleReceive = 26;

    public override int TypeId => type;

    public override void WriteExternal(IPofWriter writer)
    {
        base.WriteExternal(writer);
        var previous = writer.PofContext;
        try
        {
            writer.PofContext = TopicWire.Instance;
            fields?.Invoke(writer);
        }
        finally
        {
            writer.PofContext = previous;
        }
    }

    internal static async Task<T> SendAsync<T>(IChannel channel, int type, Action<IPofWriter>? fields,
        Func<TopicReply, T> read, CancellationToken token, string? mutation = null)
    {
        token.ThrowIfCancellationRequested();
        var request = new TopicRequest(type, fields) { ImplVersion = 1 };
        try
        {
            var status = (RequestStatus)channel.Send(request);
            var reply = (TopicReply)await status.WaitForResponseAsync(token).ConfigureAwait(false);
            return read(reply);
        }
        catch (Exception e) when (request.Status is RequestStatus { DispatchStarted: true } sent)
        {
            // Includes a partial send, lost reply or unusable confirmation.
            if (type is SimpleReceive or Receive or Seek && channel.Receiver is TopicReceiver receiver)
            {
                // A receive or seek can move the cursor before its caller
                // learns the outcome. Force an explicit reopen at
                // the durable commit point. Keep the original exception.
                receiver.Close();
                await Task.Run(channel.Close, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            if (mutation != null && (!sent.HasFailureResponse || e is RequestIncompleteException))
            {
                throw new UncertainTopicOperationException(mutation, e);
            }
            throw;
        }
    }
}

internal sealed class TopicReply : Response
{
    public override int TypeId => 0;
    public override bool ExecuteInOrder => true;

    internal TopicAssignment? Assignment { get; private set; }
    internal IReadOnlyList<int>? OwnedChannels { get; private set; }

    public override void ReadExternal(IPofReader reader)
    {
        var previous = reader.PofContext;
        try
        {
            reader.PofContext = TopicWire.Instance;
            base.ReadExternal(reader);
        }
        finally
        {
            reader.PofContext = previous;
        }
    }

    public override void Run()
    {
        // Capture ownership on the ordered reader, before the awaiting
        // continuation can race a disconnect and reassignment.
        if (Channel.Receiver is TopicReceiver receiver && !IsFailure)
        {
            if (Channel.GetRequest(RequestId)?.TypeId == TopicRequest.GetOwnedChannels)
            {
                OwnedChannels = receiver.RecordOwnership(Result);
            }
            Assignment = receiver.Current;
        }
    }
}

internal sealed class TopicEvent(int type) : Message
{
    public override int TypeId => type;
    public override bool ExecuteInOrder => true;

    internal string? PublisherEvent { get; private set; }
    internal int SubscriberEvent { get; private set; }
    internal ICollection<int>? Channels { get; private set; }

    public override void ReadExternal(IPofReader reader)
    {
        base.ReadExternal(reader);
        var previous = reader.PofContext;
        try
        {
            reader.PofContext = TopicWire.Instance;
            if (type == 6)
            {
                PublisherEvent = (string)reader.ReadObject(10);
            }
            else if (type == 25)
            {
                SubscriberEvent = reader.ReadInt32(10);
                if (SubscriberEvent == 1)
                {
                    Channels = reader.ReadCollection<int>(12, null);
                }
            }
        }
        finally
        {
            reader.PofContext = previous;
        }
    }
}

internal sealed class TopicReceiver : IReceiver
{
    private readonly int[]? _anonymous;

    internal TopicReceiver(int[]? anonymous = null)
    {
        if (anonymous != null)
        {
            _anonymous = anonymous.ToArray();
            Assign(_anonymous);
        }
    }

    public string Name => null!;
    public IProtocol Protocol => TopicProtocol.Named;

    public void RegisterChannel(IChannel channel) { }
    public void UnregisterChannel(IChannel channel) => Close(ConnectionLost(channel.Connection));
    public void OnChannelClosed(IChannel channel) => Close(ConnectionLost(channel.Connection));

    // Classic publishes Connection.Closing before cancelling the pending
    // requests, then closes the channels before clearing Connection.IsOpen.
    internal static bool ConnectionLost(IConnection connection) =>
        !connection.IsOpen || connection is Connection { Closing: not null };

    internal bool IsDisconnected(IConnection connection)
    {
        if (ConnectionLost(connection))
        {
            Close(disconnected: true);
        }
        return Volatile.Read(ref _termination) == Disconnected;
    }

    private const int Active = 0;
    private const int Disconnected = 1;
    private const int Retired = 2;
    private int _termination;
    private volatile TopicAssignment _current = new();
    internal TopicAssignment Current => _current;
    internal bool IsActive => Volatile.Read(ref _termination) == Active;

    internal void Assign(IEnumerable<int> channels) => _current = new TopicAssignment(_current, channels);

    internal IReadOnlyList<int>? RecordOwnership(object result)
    {
        // Java tracks durable allocations on the connector. An anonymous
        // subscriber can report an empty connector allocation even while
        // receiving its locally assigned channels.
        if (result is ICollection channels)
        {
            var owned = new SortedSet<int>();
            foreach (object item in channels)
            {
                if (item is not int c || c < 0 || !owned.Add(c) ||
                    (_anonymous != null && Array.BinarySearch(_anonymous, c) < 0))
                {
                    Assign([]);
                    return null;
                }
            }
            int[] effective = owned.Count == 0 && _anonymous != null ? _anonymous.ToArray() : owned.ToArray();
            Assign(effective);
            return effective;
        }
        // Revoke the previous allocation before the awaiting caller sees
        // a malformed reply. Validation failures stay off the reader thread.
        Assign([]);
        return null;
    }

    internal void CheckOpen()
    {
        if (!IsActive)
        {
            throw new InvalidOperationException("The Extend topic channel is closed. Reopen the handle.");
        }
    }

    internal void Close(bool disconnected = false)
    {
        // Preserve the first reason across cleanup. A subsequent session
        // close must not turn a peer destroy into a recoverable disconnect,
        // or erase a physical loss while the old topic is being replaced.
        if (Interlocked.CompareExchange(ref _termination, disconnected ? Disconnected : Retired, Active) == Active)
        {
            _current = new TopicAssignment();
        }
    }

    public void OnMessage(IMessage message)
    {
        switch (message)
        {
            case TopicEvent { TypeId: 6, PublisherEvent: "Connected" or "ChannelsFreed" }:
            case TopicEvent { TypeId: 25, SubscriberEvent: 3 or 4 }:
                break;
            case TopicEvent { TypeId: 25, SubscriberEvent: 1 } allocation:
                Assign(allocation.Channels ?? []);
                break;
            case TopicEvent { TypeId: 25, SubscriberEvent: 2 or 8 }:
                // Lost or Disconnected can precede allocation of the same
                // channel numbers while the physical connection stays open.
                _current = new TopicAssignment();
                break;
            default:
                Close();
                break;
        }
    }
}
