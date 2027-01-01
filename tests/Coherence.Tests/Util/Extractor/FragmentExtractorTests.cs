/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;
using System.IO;

using NUnit.Framework;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util.Daemon.QueueProcessor.Service.Peer.Initiator;
using Tangosol.Util.Processor;

namespace Tangosol.Util.Extractor;

[TestFixture]
public class FragmentExtractorTests
{
    private static ConfigurablePofContext Context() =>
        new("assembly://Coherence.Tests/Tangosol.Resources/s4hc-test-config.xml");

    private static Address AddressValue() => new("Main", "Boston", null, "02110");

    private static FragmentExtractor Projection() => new(
        new UniversalExtractor("getStreet()"),
        new UniversalExtractor("state"),
        new ChainedFragmentExtractor(new UniversalExtractor("getCity()"),
            new UniversalExtractor("substring()", new object[] { 1 }),
            IdentityExtractor.Instance,
            new UniversalExtractor("substring()", new object[] { 3 })));

    private static void CheckProjection(Fragment result)
    {
        Assert.AreEqual("Main", result.Get("street"));
        Assert.AreEqual("Main", result.Get(new UniversalExtractor("getStreet")));
        Assert.IsTrue(result.TryGetValue("state", out object state));
        Assert.IsNull(state);
        Assert.IsFalse(result.TryGetValue("zip", out _));
        var city = result.GetFragment("city");
        Assert.AreSame(city, result.GetFragment(new ReflectionExtractor("getCity")));
        Assert.AreEqual("Boston", city.Get(IdentityExtractor.Instance));
        Assert.AreEqual("oston", city.Get("$0"));
        Assert.AreEqual("ton", city.Get("$1"));
        var copy = (IDictionary<string, object>) result.ToDictionary()["city"];
        Assert.AreEqual("oston", copy["$0"]);
        copy.Clear();
        Assert.AreEqual("oston", city.Get("$0"));
    }

    [Test]
    public void ProjectsNamedAndPositionalAttributesAndRetainsNulls()
    {
        var projection = Projection();
        CheckProjection(projection.Extract(AddressValue()));
        var nested = projection.Extract(new Address()).GetFragment("city");
        Assert.IsTrue(nested.TryGetValue("$0", out object first));
        Assert.IsNull(first);
        Assert.IsTrue(nested.TryGetValue("{id}", out object identity));
        Assert.IsNull(identity);
    }

    [Test]
    public void NamesAccessorChainsAndNumbersOnlyUnnamedExtractors()
    {
        var chain = new ChainedExtractor(new UniversalExtractor("getCity()"), new UniversalExtractor("toString()"));
        var parameter = new UniversalExtractor("substring()", new object[] { 1 });
        var fields = new FragmentExtractor(
            new ChainedExtractor(new UniversalExtractor("street"), parameter),
            chain,
            new ReflectionExtractor("City"),
            new ChainedExtractor(new UniversalExtractor("city"), parameter));
        var result = fields.Extract(AddressValue());
        Assert.AreEqual("ain", result.Get("$0"));
        Assert.AreEqual("Boston", result.Get("city.toString()"));
        Assert.AreEqual("Boston", result.Get(chain));
        Assert.AreEqual("Boston", result.Get("City()"));
        Assert.AreEqual("oston", result.Get("$1"));
        Assert.Throws<ArgumentException>(() => new FragmentExtractor(IdentityExtractor.Instance, null));
        Assert.Throws<ArgumentNullException>(() => new ChainedFragmentExtractor(null, IdentityExtractor.Instance));
    }

    [Test]
    public void ReadsJavaProjectionAndResultAndWritesTheSameExtractor()
    {
        // Reproduce both Java CE 26.10 vectors with FragmentVectors.java
        // as described in tests/test-server/README.md.
        var extractorBytes = Convert.FromHexString(
            "830300005503800300004e0b676574537472656574282940800300004e0573746174654084030000800300004e096765" +
            "744369747928294001830300005503800300004e0b737562737472696e672829015701410140340040800300004e0b73" +
            "7562737472696e672829015701410340404040");
        var resultBytes = Convert.FromHexString(
            "890400005c4e030463697479890400005c4e030224304e056f73746f6e0224314e03746f6e047b69647d4e06426f7374" +
            "6f6e40067374726565744e044d61696e0573746174656440");

        var context = Context();
        object Decode(byte[] bytes)
        {
            using var reader = new DataReader(new MemoryStream(bytes));
            return context.Deserialize(reader);
        }

        byte[] Encode(object value)
        {
            using var stream = new MemoryStream();
            context.Serialize(new DataWriter(stream), value);
            return stream.ToArray();
        }

        Assert.AreEqual(extractorBytes, Encode(Projection()));
        CheckProjection(((FragmentExtractor) Decode(extractorBytes)).Extract(AddressValue()));
        var javaResult = (Fragment) Decode(resultBytes);
        CheckProjection(javaResult);
        CheckProjection((Fragment) Decode(Encode(javaResult)));
    }

    // The base connection counts sends without using the network.
    private static Channel TestChannel(int version, TcpInitiator initiator) => new()
    {
        Id = 1,
        Connection = new Connection { ConnectionManager = initiator, IsOpen = true },
        MessageFactory = NamedCacheProtocol.Instance.GetMessageFactory(version),
        Serializer = Context(),
        IsOpen = true
    };

    [TestCase(10)]
    [TestCase(11)]
    public void ProtocolCheckPrecedesTransmissionEvenInsideAComposite(int version)
    {
        var channel = TestChannel(version, new TcpInitiator { Codec = new Codec() });
        var connection = (Connection) channel.Connection;
        var request = (InvokeRequest) channel.CreateMessage(InvokeRequest.TYPE_ID);
        request.Key = "key";
        request.Processor = new ExtractorProcessor(new MultiExtractor(new IValueExtractor[] { Projection() }));
        if (version < 11)
        {
            var error = Assert.Catch<NotSupportedException>(() => channel.Send(request));
            NUnit.Framework.Assert.That(error.Message, Does.Contain("v10"));
            var status = (Request.RequestStatus) request.Status;
            Assert.AreSame(error, status.Exception);
            Assert.IsFalse(status.DispatchStarted);
            Assert.AreEqual(0, connection.StatsBytesSent);
            Assert.IsNull(channel.GetRequest(request.Id));
            Assert.IsFalse(channel.CloseOnExit);
            Assert.IsTrue(channel.IsOpen);
            channel.Send((SizeRequest) channel.CreateMessage(SizeRequest.TYPE_ID)).Cancel();
        }
        else
        {
            var status = (Request.RequestStatus) channel.Send(request);
            Assert.IsTrue(status.DispatchStarted);
            status.Cancel();
        }
        Assert.AreEqual(1, connection.StatsSent);
        Assert.Greater(connection.StatsBytesSent, 0);
    }

    [Test]
    public void UnrelatedEncodingErrorsStillReachThePeerFailureHandler()
    {
        var initiator = new FailingInitiator();
        var channel = TestChannel(10, initiator);
        var request = (SizeRequest) channel.CreateMessage(SizeRequest.TYPE_ID);
        var error = Assert.Throws<NotSupportedException>(() => channel.Send(request));
        Assert.AreSame(error, initiator.Failure);
    }

    private sealed class FailingInitiator : TcpInitiator
    {
        public Exception Failure { get; private set; }

        protected override void EncodeMessage(IMessage message, DataWriter writer, bool filter)
            => throw new NotSupportedException("Unrelated codec failure.");

        protected override void OnMessageEncodeException(Exception error, IMessage message)
            => Failure = error;
    }

    [Test]
    public void JavaProjectsNestedValuesOrRejectsTheLegacyProtocolLocally()
    {
        using var cache = (SafeNamedCache) CacheFactory.GetCache("dist-fragment-" + Guid.NewGuid().ToString("N"));
        var remote = (RemoteNamedCache) cache.NamedCache;
        var channel = remote.Channel;
        var version = channel.MessageFactory.Version;
        TestContext.WriteLine($"NamedCache protocol v{version}");
        const string key = "address";
        try
        {
            cache[key] = AddressValue();
            var processor = new ExtractorProcessor(Projection());
            if (version < 11)
            {
                Assert.Catch<NotSupportedException>(() => cache.Invoke(key, processor));
                Assert.IsTrue(channel.IsOpen);
                Assert.AreSame(channel, ((RemoteNamedCache) cache.NamedCache).Channel);
                Assert.AreEqual("Boston", cache.Invoke(key, new ExtractorProcessor(new UniversalExtractor("city"))));
            }
            else
            {
                CheckProjection((Fragment) cache.Invoke(key, processor));
                cache[key] = new Address();
                var city = ((Fragment) cache.Invoke(key, processor)).GetFragment("city");
                Assert.IsTrue(city.TryGetValue("$0", out object first));
                Assert.IsNull(first);
            }
        }
        finally
        {
            cache.Remove(key);
        }
    }
}
