/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Processing;
using Tangosol.Net.Impl;
using Tangosol.Net;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Hold real Extend replies after the proxy has executed an operation.</summary>
[TestFixture]
public class ConnectionFaultTests
{
    private const string Name = "dist-typed-faults";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [TestCase("cancel")]
    [TestCase("timeout")]
    [TestCase("disconnect")]
    [TestCase("dispose")]
    [TestCase("remove")]
    [TestCase("batch")]
    [TestCase("conditional")]
    public async Task LostWriteConfirmationIsNeverReplayed(string fault)
    {
        await using var link = new TestLink(fault == "timeout" ? "1500ms" : "10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, string>(Name);
        using var classic = CacheFactory.GetCache(Name);
        string key = Guid.NewGuid().ToString();
        using var source = new CancellationTokenSource();
        try
        {
            if (fault == "remove")
            {
                classic[key] = "original";
            }
            var reply = link.HoldReply();
            Task mutation = fault switch
            {
                "remove" => cache.RemoveAsync(key, source.Token),
                "conditional" => cache.TryAddAsync(key, "sent", source.Token),
                "batch" => cache.PutAllAsync(new System.Collections.Generic.Dictionary<string, string>
                    { [key] = "sent" }, source.Token),
                _ => cache.PutAsync(key, "sent", source.Token)
            };
            await reply.WaitAsync(Limit);
            if (fault == "remove")
            {
                Assert.IsFalse(classic.Contains(key));
            }
            else
            {
                Assert.AreEqual("sent", classic[key]);
            }
            classic[key] = "later";
            switch (fault)
            {
                case "batch":
                case "conditional":
                case "cancel":
                    source.Cancel();
                    break;
                case "remove":
                case "disconnect":
                    link.Disconnect();
                    break;
                case "dispose":
                    await session.DisposeAsync().AsTask().WaitAsync(Limit);
                    break;
            }
            await Check.ThatAsync(() => mutation.WaitAsync(Limit), Throws.TypeOf<UncertainMutationException>());
            Exception cause = mutation.Exception.InnerException.InnerException;
            if (fault is "cancel" or "batch" or "conditional")
            {
                Assert.IsInstanceOf<OperationCanceledException>(cause);
            }
            if (fault == "timeout")
            {
                Assert.IsInstanceOf<RequestTimeoutException>(cause);
            }
            if (fault is "disconnect" or "remove")
            {
                Assert.IsFalse(cache.IsReleased);
                Assert.IsNull(cache.IsDestroyed);
            }
            link.Resume();
            if (fault != "dispose")
            {
                // A late reply cannot satisfy a subsequent read. Concurrent
                // callers on a disconnected handle share one new connection.
                var reads = await Task.WhenAll(Enumerable.Range(0, 16)
                    .Select(_ => cache.GetAsync(key))).WaitAsync(Limit);
                Assert.IsTrue(reads.All(value => value == new CacheValue<string>(true, "later")));
                Assert.AreEqual(false, cache.IsDestroyed);
                Assert.AreEqual(fault is "disconnect" or "remove" ? 2 : 1, link.Connections);
            }
            Assert.AreEqual("later", classic[key]);
        }
        finally
        {
            link.Resume();
            classic.Remove(key);
        }
    }

    [Test]
    public async Task ExistingAggregationSurvivesChannelReconnect()
    {
        string name = $"dist-typed-reconnect-{Guid.NewGuid():N}";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        if (((RemoteNamedCache)classic.NamedCache).Channel.MessageFactory.Version < 13)
        {
            return;
        }
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long>(name);
        await using var sum = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.LongSum());
        try
        {
            await cache.PutAsync(1, 23L);
            Assert.AreEqual(23L, await sum.AggregateAsync());
            link.Disconnect();
            Check.That(() => cache.IsDestroyed, Is.Null.After(10000, 50));
            classic[1] = 42L;
            Assert.AreEqual(42L, await sum.AggregateAsync());
            Assert.AreEqual(2, link.Connections);
        }
        finally
        {
            await sum.RemoveAsync();
            classic.Clear();
        }
    }

    [Test]
    public async Task UnconfirmedAggregationRemovalInvalidatesHandle()
    {
        string name = $"dist-typed-unconfirmed-{Guid.NewGuid():N}";
        using var classic = (SafeNamedCache)CacheFactory.GetCache(name);
        if (((RemoteNamedCache)classic.NamedCache).Channel.MessageFactory.Version < 13)
        {
            return;
        }
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<int, long>(name);
        await using var count = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count());
        using var cancel = new CancellationTokenSource();
        try
        {
            var reply = link.HoldReply();
            var removing = count.RemoveAsync(cancel.Token);
            await reply.WaitAsync(Limit);
            var queued = count.RemoveAsync();
            cancel.Cancel();
            await Check.ThatAsync(() => removing.WaitAsync(Limit), Throws.TypeOf<UncertainMutationException>());
            await Check.ThatAsync(() => queued.WaitAsync(Limit), Throws.TypeOf<ObjectDisposedException>());
        }
        finally
        {
            link.Resume();
        }
        Assert.IsFalse((await cache.GetAsync(1)).Found);
    }

    [Test]
    public async Task CancelledColdOpenDoesNotReleaseItsReplacement()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        using var source = new CancellationTokenSource();
        var handshake = link.HoldReply();
        var opening = session.GetCacheAsync<string, string>(Name, source.Token);
        try
        {
            await handshake.WaitAsync(Limit);
            source.Cancel();
            await Check.ThatAsync(() => opening.WaitAsync(TimeSpan.FromSeconds(3)),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            link.Resume();
        }

        var replacement = await session.GetCacheAsync<string, string>(Name).WaitAsync(Limit);
        Assert.IsFalse((await replacement.GetAsync(Guid.NewGuid().ToString())).Found);
    }

    [Test]
    public async Task DisposalCancelsWaitingAcquisitionsAndDrainsTheColdOpen()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var handshake = link.HoldReply();
        var opening = session.GetCacheAsync<string, string>(Name);
        try
        {
            await handshake.WaitAsync(Limit);
            var queued = session.GetCacheAsync<string, string>(Name);
            var dispose = session.DisposeAsync().AsTask();
            var concurrentDispose = session.DisposeAsync().AsTask();
            await Check.ThatAsync(() => opening.WaitAsync(TimeSpan.FromSeconds(3)),
                Throws.InstanceOf<OperationCanceledException>());
            await Check.ThatAsync(() => queued.WaitAsync(TimeSpan.FromSeconds(3)),
                Throws.InstanceOf<OperationCanceledException>());
            link.Resume();
            await Task.WhenAll(dispose, concurrentDispose).WaitAsync(Limit);
            await Check.ThatAsync(() => session.GetCacheAsync<string, string>(Name),
                Throws.TypeOf<ObjectDisposedException>());
        }
        finally
        {
            link.Resume();
        }
    }

    [Test]
    public async Task TracesFollowEachNegotiatedChannelAcrossReconnect()
    {
        using var classic = (Tangosol.Net.Impl.SafeNamedCache)CacheFactory.GetCache(Name);
        var remote = (Tangosol.Net.Impl.RemoteNamedCache)classic.NamedCache;
        bool namedCache = remote.Channel.MessageFactory.Version >= 12;
        bool service = ((Tangosol.Net.Impl.RemoteCacheService)remote.CacheService).Channel.MessageFactory.Version >= 2;

        using var requests = new MemoryStream();
        await using var link = new TestLink("10s", requests);
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        using var current = new Activity("open").SetIdFormat(ActivityIdFormat.W3C).Start();
        var cache = await session.GetCacheAsync<string, string>(Name);
        CheckFrames(service);

        await cache.GetAsync("before");
        CheckFrames(namedCache);
        link.Disconnect();
        Check.That(() => cache.IsDestroyed, Is.Null.After(10000, 50));
        await cache.GetAsync("after").WaitAsync(Limit);
        Assert.AreEqual(2, link.Connections);
        CheckFrames(service || namedCache);
        await cache.GetAsync("recovered");
        CheckFrames(namedCache);
        current.Stop();
        await cache.GetAsync("unrelated");
        CheckFrames(false);

        void CheckFrames(bool traced)
        {
            // Inspect the complete request bytes after the response, independent of TCP chunk boundaries.
            string bytes;
            lock (requests)
            {
                bytes = Encoding.ASCII.GetString(requests.ToArray());
                requests.SetLength(0);
            }
            Assert.AreEqual(traced, bytes.Contains("traceparent"));
            Assert.AreEqual(traced, bytes.Contains(current.Id));
        }
    }

    /// <summary>Loopback bridge to the fixture's unfiltered POF proxy. No frame parsing.</summary>
    internal sealed class TestLink : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;
        private volatile TcpClient _current;
        private volatile TaskCompletionSource _arrived;
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connections;

        private readonly MemoryStream _capture;

        public TestLink(string timeout, MemoryStream capture = null)
        {
            _capture = capture;
            _listener.Start();
            int port = ((IPEndPoint) _listener.LocalEndpoint).Port;
            File.WriteAllText(Config, $"""
                <cache-config xmlns="http://schemas.tangosol.com/cache">
                  <caching-scheme-mapping>
                    <cache-mapping><cache-name>*</cache-name><scheme-name>fault</scheme-name></cache-mapping>
                  </caching-scheme-mapping>
                  <caching-schemes>
                    <remote-cache-scheme>
                      <scheme-name>fault</scheme-name><service-name>FaultClient</service-name>
                      <initiator-config>
                        <tcp-initiator><remote-addresses><socket-address>
                          <address>127.0.0.1</address><port>{port}</port>
                        </socket-address></remote-addresses></tcp-initiator>
                        <outgoing-message-handler><request-timeout>{timeout}</request-timeout></outgoing-message-handler>
                        <connect-timeout>10s</connect-timeout>
                      </initiator-config>
                    </remote-cache-scheme>
                  </caching-schemes>
                </cache-config>
                """);
            _serving = ServeAsync(_stop.Token);
        }

        public string Config { get; } = Path.GetTempFileName();
        public int Connections => Volatile.Read(ref _connections);

        public Task HoldReply()
        {
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _arrived.Task;
        }

        public void Resume() => _resume.TrySetResult();

        public void Disconnect()
        {
            _current.Dispose();
            Resume();
        }

        private async ValueTask<TcpClient> AcceptAsync(CancellationToken token)
        {
            try
            {
                return await _listener.AcceptTcpClientAsync(token);
            }
            catch (SocketException e) when (token.IsCancellationRequested &&
                                            e.SocketErrorCode == SocketError.OperationAborted)
            {
                // Windows can report WSA_OPERATION_ABORTED when stopping a pending accept.
                throw new OperationCanceledException("Listener stopped.", e, token);
            }
        }

        private async Task ServeAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await AcceptAsync(token);
                _current = client;
                Interlocked.Increment(ref _connections);
                using var server = new TcpClient();
                await server.ConnectAsync(IPAddress.Loopback, 9490, token);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                var inbound = client.GetStream();
                var outbound = server.GetStream();
                var requests = _capture == null
                    ? inbound.CopyToAsync(outbound, connection.Token)
                    : ForwardAsync(inbound, outbound, connection.Token, requests: true);
                var responses = ForwardAsync(outbound, inbound, connection.Token, requests: false);
                await Task.WhenAny(requests, responses);
                connection.Cancel();
                await Task.WhenAll(requests, responses).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private async Task ForwardAsync(NetworkStream from, NetworkStream to, CancellationToken token, bool requests)
        {
            var buffer = new byte[8192];
            int count;
            while ((count = await from.ReadAsync(buffer, token)) > 0)
            {
                if (requests)
                {
                    lock (_capture)
                    {
                        _capture.Write(buffer, 0, count);
                    }
                }
                else if (_arrived?.TrySetResult() == true)
                {
                    await _resume.Task.WaitAsync(token);
                }
                await to.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try
            {
                await _serving.WaitAsync(Limit);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // The listener was waiting for the next connection.
            }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
                File.Delete(Config);
            }
        }
    }
}
