/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Security.Principal;

using Oracle.Coherence.Client.Topics;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Run.Xml;
using Tangosol.Util;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendTopic : RemoteService, ITopicTransport
{
    private readonly string _name;
    private readonly IPrincipal? _principal;
    private readonly TopicReceiver _receiver = new();
    private IChannel _service = null!;
    private IChannel _topic = null!;
    private TopicControls _controls = null!;

    private ExtendTopic(string name, IPrincipal? principal)
    {
        _name = name;
        _principal = principal;
        ServiceName = "RemoteTopic";
    }

    // An independent initiator uses the same proxy, TLS, discovery and serializer
    // settings as the remote-cache-scheme selected by this name. Its protocols
    // never become requirements of the session's CacheService connection.
    public override ServiceType ServiceType => ServiceType.RemoteCache;

    protected override void DoConfigure(IXmlElement xml)
    {
        base.DoConfigure(xml);
        Initiator.RegisterProtocol(TopicProtocol.Service);
        Initiator.RegisterProtocol(TopicProtocol.Named);
    }

    protected override IChannel OpenChannel()
    {
        LookupProxyServiceAddress();
        return Initiator.EnsureConnection().OpenChannel(TopicProtocol.Service, "TopicServiceProxy", null, _principal);
    }

    internal static async Task<ITopicTransport> OpenAsync(DefaultConfigurableCacheFactory factory, string name,
        IPrincipal? principal, CancellationToken token)
    {
        var topic = new ExtendTopic(name, principal);
        try
        {
            await topic.WithPrincipalAsync(() =>
            {
                var scheme = factory.ResolveScheme(factory.FindSchemeMapping(name));
                if (scheme.Name != "remote-cache-scheme")
                {
                    throw new NotSupportedException($"Topic '{name}' requires a remote-cache-scheme.");
                }
                scheme.EnsureElement("initiator-config").EnsureElement("serializer").SetString("pof");
                topic.OperationalContext = factory.OperationalContext;
                topic.Configure(scheme);
                topic.Start();
                // Pin the service channel. A reconnect cannot restore an accepted
                // publisher, subscriber or its delivery ownership.
                topic._service = topic.Channel ?? throw new ConnectionException("Topic service disconnected.");
                return true;
            }, token).ConfigureAwait(false);

            var uri = await TopicRequest.SendAsync(topic._service, TopicRequest.EnsureTopic, w => w.WriteString(1, name),
                r => (string)r.Result, token).ConfigureAwait(false);
            topic._topic = await topic.AcceptAsync(uri, topic._receiver, token).ConfigureAwait(false);
            topic._controls = new TopicControls(name, topic._service, topic._topic, topic._receiver);
            return topic;
        }
        catch (Exception e)
        {
            if (topic.Initiator != null)
            {
                await topic.DisposeAsync().ConfigureAwait(false);
            }
            if (Unsupported(e))
            {
                throw new NotSupportedException("This Extend proxy does not support Topics.", e);
            }
            throw;
        }
    }

    internal static bool Unsupported(Exception? e)
    {
        // PortableException hides Exception.InnerException for a cause read
        // from POF. Do not mistake a failed route or TLS handshake for a
        // peer explicitly rejecting our optional protocols.
        for (; e != null; e = (e as PortableException)?.InnerException ?? e.InnerException)
        {
            if (e.Message is "unsupported protocol: TopicServiceProtocol" or
                "unsupported protocol: NamedTopicProtocol" or
                "could not negotiate protocol: TopicServiceProtocol" or
                "could not negotiate protocol: NamedTopicProtocol")
            {
                return true;
            }
        }
        return false;
    }

    private Task<T> WithPrincipalAsync<T>(Func<T> operation, CancellationToken token) => Task.Run(() =>
    {
        var previous = Thread.CurrentPrincipal;
        try
        {
            Thread.CurrentPrincipal = _principal;
            return operation();
        }
        finally
        {
            Thread.CurrentPrincipal = previous;
        }
    }, token);

    private Task<IChannel> AcceptAsync(string address, TopicReceiver receiver, CancellationToken token)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "channel" ||
            !int.TryParse(uri.AbsolutePath, out int id) || id <= 0 || id == _service.Id ||
            address != $"channel:{id}#NamedTopicProtocol")
        {
            throw new InvalidDataException("Invalid NamedTopic channel address.");
        }
        return WithPrincipalAsync(() => _service.Connection.AcceptChannel(uri, receiver, _principal), token);
    }

    public bool IsActive => _controls.IsActive;

    public Task<int> GetChannelCountAsync(CancellationToken token) => _controls.GetChannelCountAsync(token);

    public Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token) =>
        _controls.GetSubscriberGroupsAsync(token);

    public Task EnsureSubscriberGroupAsync(string group, CancellationToken token) =>
        _controls.EnsureSubscriberGroupAsync(group, token);

    public Task DestroySubscriberGroupAsync(string group, CancellationToken token) =>
        _controls.DestroySubscriberGroupAsync(group, token);

    public Task<long> GetRemainingMessagesAsync(string group, CancellationToken token) =>
        _controls.GetRemainingMessagesAsync(group, token);

    public Task DestroyAsync(CancellationToken token) => _controls.DestroyAsync(token);

    public async Task<IPublisherTransport> OpenPublisherAsync(CancellationToken token)
    {
        _controls.CheckOpen();
        var result = await TopicRequest.SendAsync(_service, TopicRequest.EnsurePublisher, w => w.WriteString(1, _name),
            r => (object[])r.Result, token).ConfigureAwait(false);
        if (result is not [string uri, long, long batchBytes, int count] || batchBytes <= 0 || count <= 0)
        {
            throw new InvalidDataException("Invalid Extend publisher configuration.");
        }
        var receiver = new TopicReceiver();
        var channel = await AcceptAsync(uri, receiver, token).ConfigureAwait(false);
        return new Publisher(channel, receiver, batchBytes, count);
    }

    public async Task<ISubscriberTransport> OpenSubscriberAsync(string? group, int[] channels, TopicSubscriberMode mode,
        CancellationToken token)
    {
        _controls.CheckOpen();
        // Java's connector reports only group assignments. An anonymous
        // subscriber instead owns its selected channels for its lifetime.
        int[]? anonymous = null;
        if (group == null)
        {
            anonymous = channels.Length == 0
                ? Enumerable.Range(0, await GetChannelCountAsync(token).ConfigureAwait(false)).ToArray()
                : channels;
        }
        string uri = await _controls.EnsureSubscriberAsync(group, channels, mode, token).ConfigureAwait(false);
        var receiver = new TopicReceiver(anonymous);
        var channel = await AcceptAsync(uri, receiver, token).ConfigureAwait(false);
        var subscriber = new Subscriber(channel, receiver, mode);
        if (mode == TopicSubscriberMode.Full)
        {
            try
            {
                await subscriber.InitializeAsync(group == null, token).ConfigureAwait(false);
            }
            catch
            {
                await subscriber.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        return subscriber;
    }

    public ValueTask DisposeAsync() => new(Task.Run(() =>
    {
        try
        {
            _topic?.Close();
        }
        finally
        {
            Shutdown();
        }
    }));

    internal sealed class Publisher(IChannel channel, TopicReceiver receiver, long batchBytes, int count)
        : IPublisherTransport
    {
        public Task<TopicPublishResult> PublishAsync(int index, object value, CancellationToken token)
        {
            receiver.CheckOpen();
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);
            var encoded = SerializationHelper.ToBinary(value, channel.Serializer);
            if (encoded.Length > batchBytes)
            {
                throw new ArgumentException("The value exceeds the publisher batch limit.", nameof(value));
            }
            return TopicRequest.SendAsync(channel, TopicRequest.Publish, w =>
            {
                w.WriteInt32(10, index);
                w.WriteCollection(11, new[] { encoded }, typeof(Binary));
            }, r =>
            {
                if (r.Result is TopicWire.Published result && result.Channel == index &&
                    result.Errors is null or { Count: 0 })
                {
                    if (result.Accepted == 1 && result.Status is "Success" or "Retry" or "TopicFull" &&
                        result.Results is { Count: 1 } && result.Results[0] is TopicWire.PublisherStatus status &&
                        status.Channel == index && status.Position is { Page: >= 0, Offset: >= 0 })
                    {
                        return new TopicPublishResult(TopicPublishStatus.Published, index, status.Position);
                    }
                    if (result.Accepted == 0 && result.Status == "TopicFull" && result.Results is null or { Count: 0 })
                    {
                        return new TopicPublishResult(TopicPublishStatus.Full, index);
                    }
                }
                throw new InvalidDataException("Unconfirmed Extend topic publication.");
            }, token, "publish");
        }

        public ValueTask DisposeAsync() => new(Task.Run(channel.Close));
    }

    internal sealed partial class Subscriber(IChannel channel, TopicReceiver receiver,
        TopicSubscriberMode mode = TopicSubscriberMode.Simple) : ISubscriberTransport
    {
        private readonly IConnection _connection = channel.Connection;

        public bool IsDisconnected => receiver.IsDisconnected(_connection);

        public Task<IReadOnlyList<int>> GetOwnedChannelsAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            receiver.CheckOpen();
            return TopicRequest.SendAsync<IReadOnlyList<int>>(channel, TopicRequest.GetOwnedChannels, null,
                r =>
                {
                    _ownership = r.Assignment;
                    return r.OwnedChannels ?? throw new InvalidDataException("Invalid topic channel assignment.");
                }, token);
        }

        public Task<bool> IsCommittedAsync(TopicDelivery delivery, CancellationToken token)
        {
            receiver.CheckOpen();
            return TopicRequest.SendAsync(channel, TopicRequest.IsCommitted, w =>
            {
                w.WriteInt32(10, delivery.Channel);
                w.WriteObject(11, delivery.Position);
            }, r => r.Result is bool committed
                ? committed : throw new InvalidDataException("Invalid topic commit query response."), token);
        }

        public Task<IReadOnlyList<TopicDelivery>> ReceiveAsync(int limit, CancellationToken token)
        {
            if (mode != TopicSubscriberMode.Simple)
            {
                throw new NotSupportedException("A full subscriber receives from one channel at a time.");
            }
            receiver.CheckOpen();
            return TopicRequest.SendAsync<IReadOnlyList<TopicDelivery>>(channel, TopicRequest.SimpleReceive,
                w => w.WriteInt32(11, limit), r =>
            {
                if (r.Result is not TopicWire.Received { Status: "Success", Elements: not null } result ||
                    result.Elements.Count > limit || r.Assignment == null)
                {
                    throw new InvalidDataException("Invalid Extend topic receive result.");
                }
                return result.Elements.Select(b => TopicWire.Decode(b, channel.Serializer, r.Assignment)).ToArray();
            }, token);
        }

        public async Task<TopicCommitResult> CommitAsync(TopicDelivery delivery, CancellationToken token)
        {
            receiver.CheckOpen();
            var owner = delivery.Receipt?.Owner(delivery.Channel);
            if (owner == null || owner != receiver.Current.Owner(delivery.Channel))
            {
                return new TopicCommitResult(TopicCommitStatus.Rejected);
            }
            // Consult the current assignment and re-check the original delivery
            // generation. The same channel may have been lost and regained.
            await GetOwnedChannelsAsync(token).ConfigureAwait(false);
            receiver.CheckOpen();
            if (owner != receiver.Current.Owner(delivery.Channel))
            {
                return new TopicCommitResult(TopicCommitStatus.Rejected);
            }
            return await TopicRequest.SendAsync(channel, TopicRequest.Commit, w =>
            {
                w.WriteInt32(10, delivery.Channel);
                w.WriteObject(11, delivery.Position);
            }, r =>
            {
                if (r.Result is not object[] { Length: 2 } items || items[0] is not TopicWire.Committed result ||
                    !Enum.TryParse<TopicCommitStatus>(result.Status, out var status) ||
                    !Enum.IsDefined(status) || status.ToString() != result.Status ||
                    (status != TopicCommitStatus.NothingToCommit || result.Position != null) &&
                    (result.Channel != delivery.Channel || result.Position != delivery.Position))
                {
                    throw new InvalidDataException("Invalid Extend topic commit result.");
                }
                if (status == TopicCommitStatus.Committed && owner != r.Assignment?.Owner(delivery.Channel))
                {
                    status = TopicCommitStatus.Unowned;
                }
                return new TopicCommitResult(status, result.Position);
            }, token, "commit").ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            receiver.Close(TopicReceiver.ConnectionLost(_connection));
            return new ValueTask(Task.Run(channel.Close));
        }
    }
}
