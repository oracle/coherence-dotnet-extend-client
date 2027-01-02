/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Client.Topics;
using Oracle.Coherence.Pof;
using Wire = Oracle.Coherence.Client.Grpc.Protocol.Topic;
using Request = Oracle.Coherence.Client.Grpc.Protocol.Topic.TopicServiceRequestType;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcSession
{
    public async Task<ITopicTransport> OpenTopicAsync(string name, CancellationToken token)
    {
        if (openTopics == null)
        {
            throw new NotSupportedException("No gRPC topic connection was configured.");
        }
        var connection = await openTopics(token).ConfigureAwait(false);
        try
        {
            int id = await connection.TopicRequestAsync(Request.EnsureTopic,
                new Wire.EnsureTopicRequest { Topic = name },
                response => response.Unpack<Int32Value>().Value, token).ConfigureAwait(false);
            if (id != connection.TopicProxyId)
            {
                throw new InvalidDataException("The topic proxy ID does not match its response.");
            }
            return new GrpcTopic(name, connection, openTopics, context);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

// A resource's ID and deliveries never migrate to a replacement connection.
// Closing a stream releases local access without destroying a topic or a group.
internal sealed partial class GrpcTopic(string name, GrpcConnection owner,
    Func<CancellationToken, Task<GrpcConnection>> connect, CacheCodec codec) : ITopicTransport
{
    public bool IsActive => owner.IsOpen && !owner.TopicRetired;

    public ValueTask DisposeAsync() => owner.DisposeAsync();

    private void CheckActive()
    {
        if (owner.TopicRetired)
        {
            throw new InvalidOperationException("The gRPC topic has been retired. Acquire a new handle.");
        }
        if (!owner.IsOpen)
        {
            throw new IOException("The gRPC topic was disconnected. Release it and acquire a new handle.");
        }
    }

    public async Task<int> GetChannelCountAsync(CancellationToken token)
    {
        CheckActive();
        int count = await owner.TopicRequestAsync(Request.GetChannelCount, new StringValue { Value = name },
            response => response.Unpack<Int32Value>().Value, token).ConfigureAwait(false);
        CheckActive();
        return count > 0 ? count : throw new InvalidDataException("Invalid topic channel count.");
    }

    public async Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token)
    {
        CheckActive();
        var groups = await owner.TopicRequestAsync(Request.GetSubscriberGroups, new StringValue { Value = name },
            response => response.Unpack<CollectionOfStringValues>().Values.ToArray(), token).ConfigureAwait(false);
        CheckActive();
        Array.Sort(groups, StringComparer.Ordinal);
        for (int i = 0; i < groups.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(groups[i]) || (i > 0 && groups[i] == groups[i - 1]))
            {
                throw new InvalidDataException("Invalid subscriber group list.");
            }
        }
        return groups;
    }

    public Task EnsureSubscriberGroupAsync(string group, CancellationToken token) =>
        ChangeAsync(Request.EnsureSubscriberGroup, new Wire.EnsureSubscriberGroupRequest { SubscriberGroup = group },
            "ensure subscriber group", token);

    public Task DestroySubscriberGroupAsync(string group, CancellationToken token) =>
        ChangeAsync(Request.DestroySubscriberGroup, new StringValue { Value = group }, "destroy subscriber group", token);

    public async Task DestroyAsync(CancellationToken token)
    {
        CheckActive();
        // DestroyTopic is by name. Drain prior events on the original stream
        // before dispatch. The wire protocol has no compare-and-destroy token.
        await owner.PingAsync(token).ConfigureAwait(false);
        await ChangeAsync(Request.DestroyTopic, new StringValue { Value = name }, "destroy topic", token)
            .ConfigureAwait(false);
    }

    private Task ChangeAsync(Request type, IMessage message, string operation, CancellationToken token)
    {
        CheckActive();
        return owner.TopicRequestAsync(type, message, response => response.Unpack<Empty>(), token, operation);
    }

    public async Task<long> GetRemainingMessagesAsync(string group, CancellationToken token)
    {
        CheckActive();
        int count = await owner.TopicRequestAsync(Request.GetRemainingMessages,
            new Wire.GetRemainingMessagesRequest { SubscriberGroup = group },
            response => response.Unpack<Int32Value>().Value, token).ConfigureAwait(false);
        return count >= 0 ? count : throw new InvalidDataException("Invalid remaining message count.");
    }

    public async Task<IPublisherTransport> OpenPublisherAsync(CancellationToken token)
    {
        CheckActive();
        var stream = await connect(token).ConfigureAwait(false);
        try
        {
            CheckActive();
            var info = await stream.TopicRequestAsync(Request.EnsurePublisher,
                new Wire.EnsurePublisherRequest { Topic = name },
                response => response.Unpack<Wire.EnsurePublisherResponse>(), token).ConfigureAwait(false);
            if (info.ProxyId != stream.TopicProxyId || info.ChannelCount <= 0 || info.MaxBatchSize <= 0)
            {
                throw new InvalidDataException("Invalid topic publisher response.");
            }
            CheckActive();
            return new Publisher(stream, codec, info.ChannelCount, info.MaxBatchSize);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ISubscriberTransport> OpenSubscriberAsync(string? group, int[] channels,
        TopicSubscriberMode mode, CancellationToken token)
    {
        CheckActive();
        // Java assigns anonymous subscribers locally. Its connector has no
        // durable group allocation and can return an empty ownership list.
        int[] selection = group == null && channels.Length == 0
            ? Enumerable.Range(0, await GetChannelCountAsync(token).ConfigureAwait(false)).ToArray()
            : channels.ToArray();
        Array.Sort(selection);
        var stream = await connect(token).ConfigureAwait(false);
        try
        {
            CheckActive();
            bool full = mode == TopicSubscriberMode.Full;
            IMessage request;
            if (full)
            {
                var ensure = new Wire.EnsureSubscriberRequest
                {
                    Topic = name, Channels = { channels }, CompleteOnEmpty = true
                };
                if (group != null) ensure.SubscriberGroup = group;
                request = ensure;
            }
            else
            {
                var ensure = new Wire.EnsureSimpleSubscriberRequest
                {
                    Topic = name, Channels = { channels }, CompleteOnEmpty = true
                };
                if (group != null) ensure.SubscriberGroup = group;
                request = ensure;
            }
            var type = full ? Request.EnsureSubscriber : Request.EnsureSimpleSubscriber;
            var info = await stream.TopicRequestAsync(type, request,
                response => response.Unpack<Wire.EnsureSubscriberResponse>(), token).ConfigureAwait(false);
            // Java identifies an anonymous pseudo-group by its non-zero member timestamp.
            bool matches = group == null
                ? info.GroupId is { Id: > 0 } && !string.IsNullOrWhiteSpace(info.GroupId.Name)
                : info.GroupId is { Id: 0 } && info.GroupId.Name == group;
            if (info.ProxyId != stream.TopicProxyId || info.SubscriberId == null || !matches)
            {
                throw new InvalidDataException("Invalid topic subscriber response.");
            }
            var subscriber = new Subscriber(owner, stream, codec, selection, group == null, full);
            if (full) await subscriber.InitializeAsync(token).ConfigureAwait(false);
            CheckActive();
            return subscriber;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static TopicPosition Position(Wire.TopicPosition? source)
    {
        if (source?.Position == null)
        {
            throw new InvalidDataException("Missing topic position.");
        }
        var position = source.Position.Unpack<Wire.PagedPosition>();
        if (position.Page < 0 || position.Offset < 0)
        {
            throw new InvalidDataException("Invalid paged topic position.");
        }
        return new TopicPosition(position.Page, position.Offset);
    }

    private sealed class Publisher(GrpcConnection stream, CacheCodec codec, int channels, long maxBatchSize)
        : IPublisherTransport
    {
        public Task<TopicPublishResult> PublishAsync(int channel, object value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ArgumentOutOfRangeException.ThrowIfNegative(channel);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channel, channels);
            var bytes = PofBinary.Wrap(codec.Serialize(value));
            if (bytes.Length > maxBatchSize)
            {
                throw new ArgumentException("The serialized value exceeds the publisher batch limit.", nameof(value));
            }
            var request = new Wire.PublishRequest { Channel = channel, Values = { ByteString.CopyFrom(bytes) } };
            return stream.TopicRequestAsync(Request.Publish, request,
                response => DecodePublish(channel, response.Unpack<Wire.PublishResult>()), token, "publish");
        }

        private static TopicPublishResult DecodePublish(int channel, Wire.PublishResult result)
        {
            if (result.Channel != channel)
            {
                throw new InvalidDataException("The publish result names a different channel.");
            }
            if (result.Status == Wire.PublishStatus.TopicFull && result.AcceptedCount == 0 && result.ValueStatus.Count == 0)
            {
                return new TopicPublishResult(TopicPublishStatus.Full, channel);
            }
            // The last accepted value can also fill the topic. Its position confirms publication.
            if (result.Status is not (Wire.PublishStatus.Success or Wire.PublishStatus.TopicFull) ||
                result.AcceptedCount != 1 || result.ValueStatus.Count != 1)
            {
                throw new InvalidDataException("Unexpected single-value publish result.");
            }
            var item = result.ValueStatus[0];
            if (item.Error != null)
            {
                throw new InvalidOperationException(item.Error.Message);
            }
            return new TopicPublishResult(TopicPublishStatus.Published, channel, Position(item.Position));
        }

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }

    private sealed partial class Subscriber(GrpcConnection binding, GrpcConnection stream, CacheCodec codec,
        int[] selection, bool anonymous, bool full)
        : ISubscriberTransport
    {
        // The topic and its child have independent streams. Either can observe
        // a lost connection first. A previously retired child stays retired.
        private volatile bool _lostBinding;
        private TopicAssignment? _ownership;
        private bool BindingLost => binding.IsDisconnected && stream.IsOpen && !stream.TopicRetired;
        public bool IsDisconnected => stream.IsDisconnected || _lostBinding || BindingLost;

        private bool Accepts(int channel) =>
            channel >= 0 && (selection.Length == 0 || Array.BinarySearch(selection, channel) >= 0);

        public async Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken token)
        {
            var query = new GrpcConnection.TopicCall();
            var channels = await stream.TopicRequestAsync(Request.GetOwnedChannels, null,
                message => message.Unpack<CollectionOfInt32>().Values.ToArray(), token, call: query).ConfigureAwait(false);
            if (anonymous && channels.Length == 0)
            {
                channels = selection.ToArray();
            }
            Array.Sort(channels);
            for (int i = 0; i < channels.Length; i++)
            {
                if (!Accepts(channels[i]) || (i > 0 && channels[i] == channels[i - 1]))
                {
                    throw new InvalidDataException("Invalid subscriber channel allocation.");
                }
            }
            _ownership = stream.RecordTopicOwnership(query, channels);
            return channels;
        }

        public async Task<IReadOnlyList<TopicDelivery>> ReceiveAsync(int limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (full) throw new NotSupportedException("Use a channel read on a full subscriber.");
            var request = new Wire.SimpleReceiveRequest { MaxMessages = limit };
            var call = new GrpcConnection.TopicCall();
            try
            {
                var response = await stream.TopicRequestAsync(Request.SimpleReceive, request,
                    message => message.Unpack<Wire.SimpleReceiveResponse>(), token, call: call).ConfigureAwait(false);
                if (response.Status == Wire.ReceiveStatus.ChannelExhausted && response.Values.Count == 0)
                {
                    return [];
                }
                if (response.Status != Wire.ReceiveStatus.ReceiveSuccess || response.Values.Count > limit)
                {
                    throw new InvalidDataException($"Unexpected receive result: {response.Status}.");
                }
                var deliveries = new List<TopicDelivery>(response.Values.Count);
                foreach (var item in response.Values)
                {
                    if (!Accepts(item.Channel) || item.Value.IsEmpty)
                    {
                        throw new InvalidDataException("Invalid topic element.");
                    }
                    object? value = codec.Deserialize(PofBinary.Unwrap(item.Value.Span, out _));
                    deliveries.Add(new TopicDelivery(item.Channel, Position(item.Position), value, call.AtReply)
                    {
                        Timestamp = PublishedAt(item)
                    });
                }
                return deliveries;
            }
            catch (Exception error) when (call.Dispatched)
            {
                // An interrupted receive may have advanced the server cursor.
                // Continuing on this subscriber could silently skip those values.
                stream.RetireSubscriber(error);
                throw;
            }
        }

        private static DateTimeOffset? PublishedAt(Wire.TopicElement item)
        {
            try
            {
                return item.Timestamp?.ToDateTimeOffset();
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidDataException("Invalid topic element timestamp.", error);
            }
        }

        private static Wire.ChannelAndPosition Address(TopicDelivery delivery) =>
            Address(delivery.Channel, delivery.Position);

        private static Wire.ChannelAndPosition Address(int channel, TopicPosition position) => new()
        {
            Channel = channel,
            Position = new Wire.TopicPosition
            {
                Position = Any.Pack(new Wire.PagedPosition { Page = position.Page, Offset = position.Offset })
            }
        };

        // This reads group progress on the original subscriber. It does not
        // require current channel ownership or restore the right to commit.
        public Task<bool> IsCommittedAsync(TopicDelivery delivery, CancellationToken token) =>
            stream.TopicRequestAsync(Request.IsPositionCommitted, Address(delivery),
                message => message.Unpack<BoolValue>().Value, token);

        public async Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int channel = delivery.Channel;
            var owner = delivery.Receipt?.Owner(channel);
            if (owner == null || owner != stream.TopicOwner(channel))
            {
                return new TopicCommitResult(TopicCommitStatus.Rejected);
            }
            var channels = await GetOwnedChannelsAsync(token).ConfigureAwait(false);
            if (!channels.Contains(channel) || owner != stream.TopicOwner(channel))
            {
                return new TopicCommitResult(TopicCommitStatus.Rejected);
            }
            var commit = new GrpcConnection.TopicCall(channel, owner);
            try
            {
                return await stream.TopicRequestAsync(Request.CommitPosition, Address(delivery),
                    message => DecodeCommit(delivery, message.Unpack<Wire.CommitResponse>(),
                        owner == commit.AtReply?.Owner(channel)), token, "commit", commit).ConfigureAwait(false);
            }
            catch (GrpcConnection.TopicOwnershipLostException)
            {
                // The allocation changed after the preflight, before dispatch.
                return new TopicCommitResult(TopicCommitStatus.Rejected);
            }
        }

        private static TopicCommitResult DecodeCommit(TopicDelivery delivery, Wire.CommitResponse response, bool owned)
        {
            var status = response.Status switch
            {
                Wire.CommitResponseStatus.Committed => owned ? TopicCommitStatus.Committed : TopicCommitStatus.Unowned,
                Wire.CommitResponseStatus.AlreadyCommitted => TopicCommitStatus.AlreadyCommitted,
                Wire.CommitResponseStatus.Unowned => TopicCommitStatus.Unowned,
                Wire.CommitResponseStatus.NothingToCommit => TopicCommitStatus.NothingToCommit,
                Wire.CommitResponseStatus.Rejected => TopicCommitStatus.Rejected,
                _ => throw new InvalidDataException("Unexpected commit status.")
            };
            var position = response.Position == null ? null : Position(response.Position);
            if ((status != TopicCommitStatus.NothingToCommit || position != null) &&
                (response.Channel != delivery.Channel || position != delivery.Position))
            {
                throw new InvalidDataException("Unexpected commit channel or position.");
            }
            return new TopicCommitResult(status, position);
        }

        public ValueTask DisposeAsync()
        {
            if (BindingLost) _lostBinding = true;
            return stream.DisposeAsync();
        }
    }
}
