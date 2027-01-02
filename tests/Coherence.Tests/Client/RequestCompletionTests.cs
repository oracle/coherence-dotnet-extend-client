/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util.Daemon.QueueProcessor.Service.Peer.Initiator;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Drive real channel registration without depending on proxy response timing.</summary>
[TestFixture]
public class RequestCompletionTests
{
    [Test]
    public async Task HandlesReplyBeforeAndAfterWaiting()
    {
        var channel = new TestChannel();
        var early = channel.Begin();
        var reply = new NamedCacheResponse();
        early.Response = reply;
        Assert.AreSame(reply, await early.WaitForResponseAsync(default));

        var pending = channel.Begin();
        Task<IResponse> task = pending.WaitForResponseAsync(default);
        Assert.IsFalse(task.IsCompleted);
        pending.Response = reply;
        Assert.AreSame(reply, await task);
        Assert.IsNull(channel.GetRequest(pending.Request.Id));
    }

    [Test]
    public async Task CallerContinuationDoesNotRunUnderTheStatusLock()
    {
        var channel = new TestChannel();
        var status = channel.Begin();
        var observed = status.WaitForResponseAsync(default).ContinueWith(
            _ => Monitor.IsEntered(status), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        status.Response = new NamedCacheResponse();
        Assert.IsFalse(await observed.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task CancellationUnregistersAndIgnoresLateResponse()
    {
        var channel = new TestChannel();
        var pending = channel.Begin();
        using var source = new CancellationTokenSource();
        var task = pending.WaitForResponseAsync(source.Token);
        source.Cancel();
        await Check.ThatAsync(() => task, Throws.InstanceOf<OperationCanceledException>());
        Assert.IsTrue(task.IsCanceled);
        Assert.IsNull(channel.GetRequest(pending.Request.Id));
        pending.Response = new NamedCacheResponse();
        Assert.IsTrue(task.IsCanceled);
        Assert.AreEqual(1, channel.Completions);
    }

    [Test]
    public async Task RequestDeadlineUnregisters()
    {
        var channel = new TestChannel();
        var pending = channel.Begin();
        pending.DefaultTimeoutMillis = 30;
        await Check.ThatAsync(() => pending.WaitForResponseAsync(default),
            Throws.TypeOf<RequestTimeoutException>());
        Assert.IsNull(channel.GetRequest(pending.Request.Id));
        Assert.IsFalse(pending.HasFailureResponse);
    }

    [Test]
    public async Task DistinguishesServerFailureFromTransportLoss()
    {
        var channel = new TestChannel();
        var rejected = channel.Begin();
        var disconnected = channel.Begin();
        var response = rejected.WaitForResponseAsync(default);
        var lost = disconnected.WaitForResponseAsync(default);
        rejected.Cancel(new InvalidOperationException("Rejected"), hasFailureResponse: true);
        disconnected.Cancel(new ConnectionException("Connection closed"));
        await Check.ThatAsync(() => response, Throws.InvalidOperationException);
        await Check.ThatAsync(() => lost, Throws.TypeOf<ConnectionException>());
        Assert.IsTrue(rejected.HasFailureResponse);
        Assert.IsFalse(disconnected.HasFailureResponse);
        Assert.AreEqual(2, channel.Completions);
    }

    [Test]
    public void ClosingChannelRetiresListenerBeforeFailingPendingRequests()
    {
        var cache = new RemoteNamedCache();
        var channel = new TestChannel(receiver: cache);
        var pending = channel.Begin();
        var observer = new CloseObserver(pending);
        cache.EventObserver = observer;

        Assert.IsTrue(channel.CloseInternal(false, new ConnectionException("Disconnected"), 0));
        Assert.IsTrue(pending.IsClosed);
        Assert.AreEqual(1, observer.Notifications);
        Assert.IsTrue(observer.RequestWasPending);
    }

    private sealed class CloseObserver(Request.RequestStatus pending) : RemoteNamedCache.IEventObserver
    {
        public int Notifications { get; private set; }
        public bool RequestWasPending { get; private set; }

        public void OnClosed()
        {
            Notifications++;
            RequestWasPending = !pending.IsClosed;
        }

        public void OnEvent(CacheEvent entry) => throw new InvalidOperationException();
    }

    [Test]
    public async Task ClosingChannelFailsAllOutstandingRequestsAndIgnoresLateReplies()
    {
        var channel = new TestChannel();
        var pending = Enumerable.Range(0, 64).Select(_ => channel.Begin()).ToArray();
        var waits = pending.Select(status => status.WaitForResponseAsync(default)).ToArray();
        Assert.IsTrue(channel.CloseInternal(false, new ConnectionException("Disconnected"), 0));
        await Check.ThatAsync(() => Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(10)),
            Throws.TypeOf<ConnectionException>());
        foreach (var status in pending)
        {
            Assert.IsNull(channel.GetRequest(status.Request.Id));
            status.Response = new NamedCacheResponse();
        }
        Assert.IsTrue(waits.All(wait => wait.Exception?.InnerException is ConnectionException));
        Assert.AreEqual(pending.Length, channel.Completions);
    }

    [Test]
    public async Task ReplyAndCancellationRaceHasOneTerminalState()
    {
        var channel = new TestChannel();
        using var source = new CancellationTokenSource();
        var pending = Enumerable.Range(0, 256).Select(_ => channel.Begin()).ToArray();
        var waits = pending.Select(status => status.WaitForResponseAsync(source.Token)).ToArray();
        Assert.IsTrue(waits.All(task => !task.IsCompleted));
        await Task.WhenAll(Task.Run(source.Cancel), Task.Run(() =>
        {
            foreach (var status in pending)
            {
                status.Response = new NamedCacheResponse();
            }
        }));
        try
        {
            await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // Either side may win for any individual registration.
        }
        Assert.IsTrue(waits.All(task => task.IsCompletedSuccessfully || task.IsCanceled));
        Assert.AreEqual(pending.Length, channel.Completions);
        Assert.IsTrue(pending.All(status => channel.GetRequest(status.Request.Id) == null));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HandoffIsPublishedBeforePendingRequestsAreCancelled(bool closeConnection)
    {
        var connection = new TestConnection { IsOpen = true, ConnectionManager = new TcpInitiator() };
        var channel = new TestChannel(connection);
        connection.Add(channel);
        var request = channel.Begin();
        Assert.IsNull(channel.Closing);
        bool closed = closeConnection
            ? connection.CloseInternal(false, null, 0)
            : channel.CloseInternal(false, null, 0);
        Assert.IsTrue(closed);
        Assert.IsTrue(request.IsClosed);
        Assert.IsTrue(channel.ObservedPendingClose);
        Assert.IsTrue(channel.Closing.IsCompletedSuccessfully);
        if (closeConnection)
        {
            Assert.AreSame(connection.Closing, channel.Closing);
        }
    }

    private sealed class TestConnection : Connection
    {
        public void Add(Channel channel) => RegisterChannel(channel);
    }

    [TestCase(ConnectionEventType.Closed)]
    [TestCase(ConnectionEventType.Error)]
    public void DelayedDisconnectOnlyReleasesItsOwnConnection(ConnectionEventType eventType)
    {
        var service = new TestCacheService();
        var old = new TestChannel();
        var current = new TestChannel();
        service.Install(current);
        service.NotifyDisconnect(old, eventType);
        Assert.AreSame(current, service.Channel);
        Assert.AreEqual(1, service.CacheNames.Count);
        service.NotifyDisconnect(current, eventType);
        Assert.IsNull(service.Channel);
        Assert.AreEqual(0, service.CacheNames.Count);
    }

    private sealed class TestCacheService : RemoteCacheService
    {
        public void Install(IChannel channel)
        {
            Channel = channel;
            StoreRemoteNamedCache.PutCache(new RemoteNamedCache { CacheName = "replacement" });
        }

        public void NotifyDisconnect(IChannel channel, ConnectionEventType eventType)
        {
            var args = new ConnectionEventArgs(channel.Connection, eventType);
            if (eventType == ConnectionEventType.Error)
            {
                OnConnectionError(this, args);
            }
            else
            {
                OnConnectionClosed(this, args);
            }
        }
    }

    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(false, false, false)]
    public void OnlyACleanPeerCloseOnALiveConnectionSignalsDestruction(
        bool connected, bool hasCause, bool destroyed)
    {
        var connection = new Connection { IsOpen = connected, ConnectionManager = new TcpInitiator() };
        var channel = new TestChannel(connection);
        channel.CloseFromPeer(hasCause ? new ConnectionException("Proxy failure") : null);
        Assert.IsFalse(channel.IsOpen);
        Assert.AreEqual(destroyed, channel.ClosedByPeer);
    }

    [Test]
    public void FailedPostUnregisters()
    {
        var channel = new TestChannel { FailPost = true };
        var request = new GetAllRequest();
        Assert.Throws<InvalidOperationException>(() => channel.Send(request));
        Assert.IsNull(channel.GetRequest(request.Id));
        Assert.AreEqual(1, channel.Completions);
    }

    private sealed class TestChannel : Channel
    {
        private int _completions;
        public int Completions => _completions;
        public bool FailPost { get; init; }

        public bool ObservedPendingClose { get; private set; }

        public TestChannel(Connection connection = null, RemoteNamedCache receiver = null)
        {
            Id = 1;
            Receiver = receiver;
            Connection = connection ?? new Connection { ConnectionManager = new TcpInitiator() };
            IsOpen = true;
        }

        // The test drives the close directly without an initiator service thread.
        public override void Close(bool notify, Exception e) => CloseInternal(notify, e, 0);

        public Request.RequestStatus Begin() => (Request.RequestStatus)Send(new GetAllRequest());

        public override void OnRequestCompleted(IStatus status)
        {
            ObservedPendingClose = IsOpen && Closing is { IsCompleted: false };
            base.OnRequestCompleted(status);
            Interlocked.Increment(ref _completions);
        }

        protected override void Post(IMessage message)
        {
            if (FailPost)
            {
                throw new InvalidOperationException("Send failed");
            }
        }
    }
}
