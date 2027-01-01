/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Grpc;
using Tangosol.Run.Xml;
using Legacy = Tangosol.Net;

if (args is not [var configuration, var endpoint])
{
    await Console.Error.WriteLineAsync("Usage: OrderMigration <Extend cache XML path> <gRPC endpoint URI>");
    return 2;
}

const string cacheName = "orders";
string order = Guid.NewGuid().ToString("N");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;

// This standalone application owns the classic factory. In a running application,
// keep its existing startup and shutdown code.
using var xml = File.OpenText(configuration);
Legacy.CacheFactory.Configure(XmlHelper.LoadXml(xml), null);
try
{
    using var classic = Legacy.CacheFactory.GetCache(cacheName);
    classic[order] = "placed";
    try
    {
        await using (var extend = await Coherence.CreateBuilder().UseExtend(configuration).ConnectAsync(token))
        {
            await AdvanceAsync(extend, order, "placed", "paid", token);
            await using (var grpc = await Coherence.CreateBuilder().UseGrpc(new Uri(endpoint)).ConnectAsync(token))
            {
                await AdvanceAsync(grpc, order, "paid", "shipped", token);
            }

            var orders = await extend.GetCacheAsync<string, string>(cacheName, token);
            if (await orders.GetAsync(order, token) != new CacheValue<string>(true, "shipped"))
            {
                throw new InvalidOperationException("Extend missed the gRPC update.");
            }
        }

        if (!Equals(classic[order], "shipped"))
        {
            throw new InvalidOperationException("The classic reader missed the final update.");
        }
        Console.WriteLine($"Order {order} placed in classic, paid via Extend and shipped via gRPC.");
    }
    finally
    {
        classic.Remove(order);
    }
}
finally
{
    Legacy.CacheFactory.Shutdown();
}
return 0;

// Use the same atomic transition with either provider. A false result means
// the order was absent or in another state. No read followed by a blind write.
static async Task AdvanceAsync(ICoherenceSession session, string order, string expected, string next,
    CancellationToken token)
{
    var orders = await session.GetCacheAsync<string, string>(cacheName, token);
    if (!await orders.TryUpdateAsync(order, next, expected, token))
    {
        throw new InvalidOperationException($"Expected order {order} to be {expected}.");
    }
}
