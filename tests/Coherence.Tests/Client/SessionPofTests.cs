/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Client;

/// <summary>Exercise private session registries against two named proxy scopes.</summary>
[TestFixture]
public class SessionPofTests
{
    private const string Scoped = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-typed-scoped.xml";
    private const string BuiltIns = "assembly://Coherence/Tangosol.Config/coherence-pof-config.xml";

    [TestCase(true)]
    [TestCase(false)]
    public async Task IndependentRegistriesShareWireIds(bool closeOrders)
    {
        string config = Path.GetTempFileName();
        const string name = "dist-session-registration";
        string key = Guid.NewGuid().ToString();
        using var classic = CacheFactory.GetCache(name);
        try
        {
            await File.WriteAllTextAsync(config, (await ReadConfigAsync()).Replace("Orders", "Billing"));

            ExtendOptions captured = null;
            var builder = Coherence.CreateBuilder().UseExtend(Scoped, options =>
            {
                captured = options.UsePof(BuiltIns).RegisterPof<OrderLabel>(8110);
            });
            captured.UsePof("does-not-exist.xml");
            await using var orders = await builder.ConnectAsync();
            await using var billing = await Coherence.CreateBuilder().UseExtend(config,
                o => o.UsePof(BuiltIns).RegisterPof<InvoiceLabel>(8110)).ConnectAsync();
            var left = await orders.GetCacheAsync<string, OrderLabel>(name);
            var right = await billing.GetCacheAsync<string, InvoiceLabel>(name);
            await left.PutAsync(key, new OrderLabel { Text = "placed" });
            Assert.AreEqual("placed", (await right.GetAsync(key)).Value.Text);
            await right.PutAsync(key, new InvoiceLabel { Text = "billed" });
            Assert.AreEqual("billed", (await left.GetAsync(key)).Value.Text);
            await (closeOrders ? orders : billing).DisposeAsync();
            if (closeOrders)
            {
                Assert.AreEqual("billed", (await right.GetAsync(key)).Value.Text);
                await right.RemoveAsync(key);
            }
            else
            {
                Assert.AreEqual("billed", (await left.GetAsync(key)).Value.Text);
                await left.RemoveAsync(key);
            }
            var original = new ConfigurablePofContext();
            Assert.IsFalse(original.IsUserType(typeof(OrderLabel)));
            Assert.IsFalse(original.IsUserType(typeof(InvoiceLabel)));
            Assert.AreEqual(4002, original.GetUserTypeIdentifier(typeof(OrderKey)));
            classic[key] = "classic";
            Assert.AreEqual("classic", classic[key]);
        }
        finally
        {
            classic.Remove(key);
            File.Delete(config);
        }
    }

    [Test]
    public async Task InvalidRegistrationFailsBeforeOpeningAChannel()
    {
        Assert.Throws<ArgumentException>(() => Coherence.CreateBuilder()
            .UseExtend(Scoped, o => o.RegisterPof<OrderLabel>(8110).RegisterPof<InvoiceLabel>(8110)));
        Assert.Throws<ArgumentException>(() => Coherence.CreateBuilder()
            .UseExtend(Scoped, o => o.RegisterPof<OrderLabel>(8110).RegisterPof<OrderLabel>(8111)));
        var builder = Coherence.CreateBuilder().UseExtend(Scoped, o => o.RegisterPof<OrderLabel>(4002));
        await Check.ThatAsync(() => builder.ConnectAsync(), Throws.InvalidOperationException);
    }

    private static async Task<string> ReadConfigAsync()
    {
        using var resource = typeof(SessionPofTests).Assembly
            .GetManifestResourceStream("Tangosol.Resources.s4hc-typed-scoped.xml");
        using var reader = new StreamReader(resource);
        return await reader.ReadToEndAsync();
    }

    [TestCase("<connect-timeout>", "<serializer>json</serializer><connect-timeout>")]
    [TestCase("ScopedProxy", "Orders:ScopedProxy")]
    [TestCase("name-service-addresses", "remote-addresses")]
    public async Task RejectsAmbiguousConfiguration(string original, string replacement)
    {
        string config = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(config, (await ReadConfigAsync()).Replace(original, replacement));
            await Check.ThatAsync(() => Coherence.CreateBuilder().UseExtend(config).ConnectAsync(),
                Throws.ArgumentException);
        }
        finally
        {
            File.Delete(config);
        }
    }

    public class OrderLabel : IPortableObject
    {
        public string Text { get; set; }
        public void ReadExternal(IPofReader reader) => Text = reader.ReadString(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteString(0, Text);
    }

    public sealed class InvoiceLabel : OrderLabel { }
}
