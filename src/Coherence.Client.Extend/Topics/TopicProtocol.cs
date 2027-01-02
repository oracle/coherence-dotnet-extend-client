/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Topics;
using Tangosol.IO.Pof;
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
    internal const int EnsureSimpleSubscriber = 12;

    // NamedTopic v1
    internal const int GetRemainingMessages = 1;
    internal const int EnsureSubscriberGroup = 2;
    internal const int DestroySubscriberGroup = 3;
    internal const int Publish = 7;
    internal const int GetOwnedChannels = 13;
    internal const int Commit = 17;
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
            if (mutation != null && !sent.HasFailureResponse)
            {
                throw new UncertainTopicOperationException(mutation, e);
            }
            if (type == SimpleReceive && channel.Receiver is TopicReceiver receiver)
            {
                // A receive may have advanced the subscriber's cursor even if
                // its caller never saw the rows. Force an explicit reopen at
                // the durable commit point. Keep the original exception.
                receiver.Close();
                await Task.Run(channel.Close, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
                receiver.Assign(((ICollection)Result).Cast<int>());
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
    public string Name => null!;
    public IProtocol Protocol => TopicProtocol.Named;

    public void RegisterChannel(IChannel channel) { }
    public void UnregisterChannel(IChannel channel) => Close();
    public void OnChannelClosed(IChannel channel) => Close();

    private volatile TopicAssignment _current = new();
    private volatile bool _closed;
    internal TopicAssignment Current => _current;
    internal bool IsActive => !_closed;

    internal void Assign(IEnumerable<int> channels) => _current = new TopicAssignment(_current, channels);

    internal void CheckOpen()
    {
        if (_closed)
        {
            throw new InvalidOperationException("The Extend topic channel is closed. Reopen the handle.");
        }
    }

    internal void Close()
    {
        _closed = true;
        _current = new TopicAssignment();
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
