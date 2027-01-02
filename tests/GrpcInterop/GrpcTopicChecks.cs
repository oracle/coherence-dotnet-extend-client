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
            caller.Cancel();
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

        var joining = topic.OpenSubscriberAsync("workers", token);
        subscriber.Reply(await subscriber.NextAsync(Request.EnsureSimpleSubscriber),
            new Wire.EnsureSubscriberResponse
            {
                ProxyId = 7, SubscriberId = new Wire.SubscriberId { Id = 1 },
                GroupId = new Wire.SubscriberGroupId { Name = "workers" }
            });
        await using var group = await joining;
        var element = new Wire.TopicElement
        {
            Channel = 1, Position = position,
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
            return row;
        }

        // A disconnect can leave TCP up and return the same numeric channel.
        var first = await Read();
        var stale = group.CommitAsync(first, token);
        long probe = await subscriber.NextAsync(Request.GetOwnedChannels);
        subscriber.Event(Wire.SubscriberEventType.SubscriberDisconnected);
        subscriber.Event(Wire.SubscriberEventType.SubscriberChannelAllocation, 1);
        subscriber.Reply(probe, channels);
        Check((await stale).Status == TopicCommitStatus.Rejected, "A stale commit was dispatched.");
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
            caller.Cancel();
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
        Console.WriteLine("Verified gRPC topic ownership, lost replies, commit outcomes and receive limits.");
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

        internal Task<GrpcConnection> OpenAsync(CancellationToken token) =>
            GrpcConnection.ConnectAsync(this, new InitRequest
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
        public async Task<bool> MoveNext(CancellationToken token)
        {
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

        internal async Task<long> NextAsync(Request expected)
        {
            var request = await _requests.Reader.ReadAsync(deadline);
            var frame = request.Message.Unpack<Wire.TopicServiceRequest>();
            int id = expected is Request.EnsurePublisher or Request.EnsureSimpleSubscriber ? 0 : 7;
            Check(frame.Type == expected && frame.ProxyId == id, $"Unexpected {frame.Type} for {frame.ProxyId}.");
            return request.Id;
        }

        internal void Event(Wire.SubscriberEventType type, params int[] channels) =>
            Respond(0, new Wire.SubscriberEvent { Type = type, Channels = { channels } }, Wire.ResponseType.Event);

        internal void Reply(long id, IMessage message)
        {
            Respond(id, message, Wire.ResponseType.Message);
            _responses.Writer.TryWrite(new ProxyResponse { Id = id, Complete = new Complete() });
        }

        private void Respond(long id, IMessage message, Wire.ResponseType type) =>
            _responses.Writer.TryWrite(new ProxyResponse
            {
                Id = id, Message = Any.Pack(new Wire.TopicServiceResponse
                    { ProxyId = 7, Type = type, Message = Any.Pack(message) })
            });
    }
}
