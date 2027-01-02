/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Samples.Classic;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Util;
#if ASPNET
using Microsoft.AspNetCore.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tangosol.Web;
#endif

// Compare actual loaded identities, including version, culture and public key token.
var identities = new List<string> { typeof(INamedCache).Assembly.FullName };

#if ASPNET
identities.Add(typeof(CoherenceSessionOptions).Assembly.FullName);
if (new CoherenceSessionOptions().CacheName != "aspnet-session-storage")
{
    throw new InvalidOperationException("Unexpected session store default.");
}
if (args is ["--handoff", var path, var id, var step])
{
    await SessionHandoff.RunAsync(path, id, int.Parse(step));
    await File.WriteAllLinesAsync("identities.txt", identities);
    return;
}
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
builder.Services.UseCoherenceSession(options => options.CacheConfig = "classic-cache.xml");
using var host = builder.Build();
var store = host.Services.GetRequiredService<ISessionStore>();
var time = TimeSpan.FromMinutes(1);
var key = Guid.NewGuid().ToString("N");
var session = store.Create(key, time, time, () => true, true);
session.Set("cart", [1, 2, 3]);
await session.CommitAsync();
if (args is ["--resume"])
{
    var resumed = store.Create(key, time, time, () => true, false);
    await resumed.LoadAsync();
    if (!resumed.TryGetValue("cart", out var bytes) || !bytes.AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }))
    {
        throw new InvalidOperationException("Session store package failed to restore local state.");
    }
    Console.WriteLine($"ASP.NET session resumed on {Environment.Version}.");
}
#endif
await File.WriteAllLinesAsync("identities.txt", identities);

var pof = new ConfigurablePofContext();
if (pof.GetUserTypeIdentifier(typeof(Order)) != 1001 || pof.GetType(10) != typeof(NullFilter))
{
    throw new InvalidOperationException("Missing application or embedded POF registration.");
}

using INamedCache orders = CacheFactory.GetCache("orders");
orders[42L] = SerializationHelper.ToBinary(new Order { State = "placed" }, pof);
var order = (Order)SerializationHelper.FromBinary((Binary)orders[42L], pof);
if (order.State != "placed")
{
    throw new InvalidOperationException("Classic cache or POF round trip failed.");
}

namespace Oracle.Coherence.Samples.Classic
{
    /// <summary>Application type registered in classic-pof.xml.</summary>
    public class Order : IPortableObject
    {
        public string State { get; set; }

        public void ReadExternal(IPofReader reader) => State = reader.ReadString(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteString(0, State);
    }
}
