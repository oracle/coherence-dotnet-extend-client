/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net.Security;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Topics;
using Wire = Oracle.Coherence.Client.Grpc.Protocol.Topic;
using Request = Oracle.Coherence.Client.Grpc.Protocol.Topic.TopicServiceRequestType;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcConnection
{
    private const string TopicService = "TopicService";
    private TopicStream? _topic;

    internal sealed class TopicCall(int channel = -1, object? owner = null)
    {
        internal bool Dispatched { get; set; }
        internal TopicAssignment? AtReply { get; set; }
        internal bool CanDispatch(TopicAssignment current) => owner == null || current.Owner(channel) == owner;
    }

    internal sealed class TopicOwnershipLostException : Exception;

    // A stream owns exactly one proxy. Closing it retires every pending call and
    // its server resource even if the caller never received the Ensure response.
    private sealed class TopicStream
    {
        internal int ProxyId { get; private set; }
        internal TopicAssignment Assignment { get; private set; } = new();

        internal void Bind(int id)
        {
            if (id <= 0 || (ProxyId != 0 && id != ProxyId))
            {
                throw new InvalidDataException("Unexpected topic proxy ID.");
            }
            ProxyId = id;
        }

        internal void Assign(IEnumerable<int> channels) => Assignment = new(Assignment, channels);

        internal void ReceiveEvent(Any message)
        {
            var frame = message.Unpack<Wire.TopicServiceResponse>();
            if (frame.Type != Wire.ResponseType.Event || frame.Message == null)
            {
                throw new InvalidDataException("Invalid TopicService event.");
            }
            // A lifecycle notification can arrive before Ensure completes.
            Bind(frame.ProxyId);
            var payload = frame.Message;
            if (payload.Is(Wire.SubscriberEvent.Descriptor))
            {
                var change = payload.Unpack<Wire.SubscriberEvent>();
                switch (change.Type)
                {
                    case Wire.SubscriberEventType.SubscriberChannelAllocation:
                        Assign(change.Channels);
                        return;
                    case Wire.SubscriberEventType.SubscriberChannelsLost:
                    case Wire.SubscriberEventType.SubscriberDisconnected:
                        // The same numeric channel may be reassigned after a loss.
                        Assignment = new();
                        return;
                    case Wire.SubscriberEventType.SubscriberChannelPopulated:
                    case Wire.SubscriberEventType.SubscriberChannelHead:
                        return;
                }
            }
            else if (payload.Is(Wire.PublisherEvent.Descriptor))
            {
                if (payload.Unpack<Wire.PublisherEvent>().Type is Wire.PublisherEventType.PublisherConnected
                    or Wire.PublisherEventType.PublisherChannelsFreed)
                {
                    return;
                }
            }
            throw new IOException("The topic proxy is no longer active.");
        }
    }

    internal static async Task<GrpcConnection> OpenTopicStreamAsync(Uri endpoint, string scope, TimeSpan heartbeat,
        TimeSpan timeout, Action<SslClientAuthenticationOptions>? configureTls, CancellationToken token)
    {
        var init = GrpcProvider.CreateInit(scope, heartbeat);
        init.Protocol = TopicService;
        init.ProtocolVersion = init.SupportedProtocolVersion = 1;
        try
        {
            return await ConnectAsync(endpoint, init, timeout, token, configureTls).ConfigureAwait(false);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented ||
            error.StatusCode == StatusCode.FailedPrecondition &&
            error.Status.Detail.Contains(TopicService, StringComparison.Ordinal))
        {
            throw new NotSupportedException("The gRPC proxy does not support TopicService v1.", error);
        }
    }

    internal object? TopicOwner(int channel)
    {
        lock (_gate)
        {
            return _topic!.Assignment.Owner(channel);
        }
    }

    internal void RecordTopicOwnership(TopicCall call, IEnumerable<int> channels)
    {
        lock (_gate)
        {
            // A newer allocation event takes precedence over the ownership query.
            if (_topic!.Assignment == call.AtReply)
            {
                _topic.Assign(channels);
            }
        }
    }

    internal async Task<T> TopicRequestAsync<T>(Request type, IMessage? body, Func<Any, T> decode,
        CancellationToken token, string? mutation = null, TopicCall? call = null)
    {
        var request = new Wire.TopicServiceRequest { Type = type };
        if (body != null)
        {
            request.Message = Any.Pack(body);
        }
        lock (_gate)
        {
            request.ProxyId = _topic!.ProxyId;
        }

        var reply = await SendAsync(new ProxyRequest { Message = Any.Pack(request) }, mutation, token,
            topic: call ?? new TopicCall()).ConfigureAwait(false);
        try
        {
            var response = reply.Message.Unpack<Wire.TopicServiceResponse>();
            if (response.Type != Wire.ResponseType.Message || response.Message == null)
            {
                throw new InvalidDataException("Missing TopicService reply.");
            }
            lock (_gate)
            {
                _topic.Bind(response.ProxyId);
            }

            if (response.Message.Is(ErrorMessage.Descriptor))
            {
                throw new InvalidOperationException(response.Message.Unpack<ErrorMessage>().Message);
            }
            return decode(response.Message);
        }
        catch (Exception error) when (mutation != null && error is InvalidDataException or InvalidProtocolBufferException)
        {
            throw new UncertainTopicOperationException(mutation, error);
        }
    }

    internal int TopicProxyId
    {
        get
        {
            lock (_gate)
            {
                return _topic!.ProxyId;
            }
        }
    }

    internal void RetireSubscriber(Exception cause) => Stop(cause);
}
