/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net.Cache;
using Tangosol.Net.Cache.Support;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.CacheService;
using Tangosol.Net.Messaging.Impl.NamedCache;
using CacheEvent = Tangosol.Net.Messaging.Impl.NamedCache.CacheEvent;

namespace Tangosol.Client;

[TestFixture]
public class ExtendTracingTests
{
    private const string State = "vendor=opaque";
    private static readonly Codec Codec = new();
    private Activity _ambient;

    [SetUp]
    public void Isolate()
    {
        _ambient = Activity.Current;
        Activity.Current = null;
    }

    [TearDown]
    public void Restore() => Activity.Current = _ambient;

    // An independent wire contract, including responses, notifications and cookie-bearing messages.
    private static IEnumerable<(Protocol Protocol, int Version, int Id, int Field)> Contracts()
    {
        foreach (var (id, field) in new (int, int)[] { (0, 6), (1, 2), (2, 2) })
        {
            yield return (CacheServiceProtocol.Instance, 2, id, field);
        }
        foreach (var (id, field) in new (int, int)[]
        {
            (0, 6), (1, 1), (2, 2), (3, 2), (4, 2), (5, 5), (6, 3), (7, 2), (8, 2), (9, 2),
            (10, 2), (11, 6), (12, 7), (13, 10), (21, 2), (31, 3), (32, 2), (41, 5), (42, 5),
            (51, 3), (52, 3), (53, 3), (54, 3), (55, 4), (56, 0), (61, 1), (1000, 9)
        })
        {
            yield return (NamedCacheProtocol.Instance, 12, id, field);
        }
    }

    private static Channel Open(Protocol protocol, int version) => new()
    {
        MessageFactory = protocol.GetMessageFactory(version),
        Serializer = new SimplePofContext()
    };

    private static byte[] Encode(Channel channel, Message message)
    {
        using var buffer = new MemoryStream();
        Codec.Encode(channel, message, new DataWriter(buffer));
        return buffer.ToArray();
    }

    private static Message Decode(Channel channel, byte[] bytes)
    {
        using var reader = new DataReader(new MemoryStream(bytes));
        return (Message)Codec.Decode(channel, reader);
    }

    private static Activity StartTrace()
    {
        var activity = new Activity("caller")
            .SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        activity.TraceStateString = State;
        return activity.Start();
    }

    [Test]
    public void CarrierAtEveryNegotiatedFieldRoundTripsAndDoesNotLeak()
    {
        var frames = new List<string>();
        foreach (var (protocol, version, id, field) in Contracts())
        {
            var channel = Open(protocol, version);
            var message = (Message)channel.CreateMessage(id);
            if (message is CacheServiceRequest request)
            {
                request.CacheName = "dist-trace";
            }
            var untraced = Encode(channel, message);
            using (var activity = StartTrace())
            {
                var frame = Encode(channel, message);
                using var input = new DataReader(new MemoryStream(frame));
                var reader = new PofStreamReader.UserTypeReader(input, channel, input.ReadPackedInt32(),
                    input.ReadPackedInt32());
                IDictionary carrier = reader.ReadDictionary(field, null);
                Assert.IsNotNull(carrier, message.GetType().Name);
                Assert.AreEqual(activity.Id, carrier["traceparent"]);
                Assert.AreEqual(State, carrier["tracestate"]);
                CheckRemote(Decode(channel, frame), activity);
                frames.Add($"{activity.Id} {Convert.ToBase64String(frame)}");
            }
            Assert.AreEqual(untraced, Encode(channel, message), message.GetType().Name);
            Assert.IsNull(Decode(channel, untraced).Trace);
            frames.Add($"- {Convert.ToBase64String(untraced)}");
        }

        // The dedicated Java interop lane supplies its own OpenTelemetry classpath.
        if (Environment.GetEnvironmentVariable("COHERENCE_TRACE_CLASSPATH") is string classpath)
        {
            VerifyJava(classpath, frames);
            var marker = Path.Combine(Environment.GetEnvironmentVariable("COHERENCE_TRACE_RESULTS"),
                $"net{Environment.Version.Major}.0");
            File.WriteAllText(marker, frames.Count.ToString());
        }
    }

    private static void CheckRemote(Message message, Activity activity)
    {
        Assert.IsNotNull(message.Trace, message.GetType().Name);
        var context = message.Trace.Context;
        Assert.IsTrue(context.IsRemote);
        Assert.AreEqual(activity.TraceId, context.TraceId);
        Assert.AreEqual(activity.SpanId, context.SpanId);
        Assert.AreEqual(activity.ActivityTraceFlags, context.TraceFlags);
        Assert.AreEqual(State, context.TraceState);
    }

    [Test]
    public void DowngradeKeepsOriginalBytesWithAnActiveTrace()
    {
        foreach (var (protocol, version, id, _) in Contracts())
        {
            var current = Open(protocol, version);
            var older = Open(protocol, version - 1);
            var message = (Message)older.CreateMessage(id);
            var bytes = Encode(older, message);
            using var activity = StartTrace();
            Assert.IsNotNull(Decode(current, Encode(current, (Message)current.CreateMessage(id))).Trace);
            Assert.AreEqual(bytes, Encode(older, message), message.GetType().Name);
            Assert.IsNull(Decode(older, bytes).Trace);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SynchronousAndQueuedListenersAreIsolated(bool traced)
    {
        var channel = Open(NamedCacheProtocol.Instance, 12);
        var cache = new ActiveCache();
        channel.Receiver = cache;
        var notification = (CacheEvent)channel.CreateMessage(CacheEvent.TYPE_ID);
        notification.IsTruncate = true;
        ActivityContext parent;
        byte[] bytes;
        using (var sender = traced ? StartTrace() : null)
        {
            bytes = Encode(channel, notification);
            parent = sender?.Context ?? default;
        }

        using var unrelated = StartTrace();
        RunnableCacheEvent queued = null;
        Activity sync = null;
        Activity asyncListener = null;
        cache.DeactivationListeners.Add(new Listener(evt =>
        {
            sync = Activity.Current;
            queued = RunnableCacheEvent.Instantiate(evt, new Listener(_ =>
            {
                asyncListener = Activity.Current;
                throw new InvalidOperationException("listener failed");
            }));
        }));
        var received = Decode(channel, bytes);
        received.Channel = channel;
        received.Run();
        Assert.AreSame(unrelated, Activity.Current);
        Assert.IsNotNull(queued);
        Assert.Throws<InvalidOperationException>(() => queued.Run());
        Assert.AreSame(unrelated, Activity.Current);
        if (traced)
        {
            Assert.AreEqual(parent.TraceId, sync.TraceId);
            Assert.AreEqual(parent.SpanId, sync.ParentSpanId);
            Assert.AreEqual(parent.TraceId, asyncListener.TraceId);
            Assert.AreEqual(sync.SpanId, asyncListener.ParentSpanId);
            Assert.AreEqual(State, asyncListener.TraceStateString);
        }
        else
        {
            Assert.IsNull(sync);
            Assert.IsNull(asyncListener);
        }
    }

    private sealed class ActiveCache : RemoteNamedCache
    {
        public override bool IsActive => true;
    }

    private sealed class Listener(Action<CacheEventArgs> updated) : ICacheListener
    {
        public void EntryInserted(CacheEventArgs evt) => Assert.Fail();
        public void EntryUpdated(CacheEventArgs evt) => updated(evt);
        public void EntryDeleted(CacheEventArgs evt) => Assert.Fail();
    }

    private static void VerifyJava(string classpath, List<string> frames)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, frames);
            using var process = Process.Start(new ProcessStartInfo("java")
            {
                UseShellExecute = false,
                ArgumentList =
                {
                    "-Dotel.traces.exporter=logging", "-Dotel.metrics.exporter=none", "-Dotel.logs.exporter=none",
                    "-Dotel.service.name=dotnet-extend-tests",
                    "-Dotel.propagators=tracecontext", "-cp", classpath,
                    Environment.GetEnvironmentVariable("COHERENCE_TRACE_SOURCE"), path
                }
            });
            if (!process.WaitForExit(60000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("Java tracing interop timed out.");
            }
            Assert.AreEqual(0, process.ExitCode);
            var replies = File.ReadAllLines(path);
            Assert.AreEqual(frames.Count, replies.Length);
            int i = 0;
            foreach (var (protocol, version, id, _) in Contracts())
            {
                var channel = Open(protocol, version);
                var traced = Decode(channel, Convert.FromBase64String(replies[i]));
                Assert.AreEqual(id, traced.TypeId);
                Assert.IsTrue(ActivityContext.TryParse(frames[i].Split(' ')[0], State, true, out var expected));
                Assert.AreEqual(expected, traced.Trace.Context);
                Assert.IsNull(Decode(channel, Convert.FromBase64String(replies[i + 1])).Trace);
                i += 2;
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
