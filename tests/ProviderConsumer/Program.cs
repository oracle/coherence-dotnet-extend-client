/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Reflection;
using ProviderConsumer;
using Oracle.Coherence.Client;
#if EXTEND || BOTH
using Oracle.Coherence.Client.Extend;
#endif
#if GRPC || BOTH
using Oracle.Coherence.Client.Grpc;
#endif

// This executable is built four times with different direct package references.
foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "Coherence*.dll"))
{
    var name = AssemblyName.GetAssemblyName(file);
    if (Convert.ToHexStringLower(name.GetPublicKeyToken() ?? []) != "0ada89708fdf1f9a")
    {
        throw new InvalidDataException($"Unexpected assembly identity for {name}.");
    }
}

#if API
try
{
    await using var unexpected = await Coherence.CreateBuilder().ConnectAsync();
    throw new InvalidDataException("The shared API connected without a provider.");
}
catch (InvalidOperationException)
{
    Console.WriteLine($"{Environment.Version} shared API loaded without a provider.");
}
#else
#if EXTEND || BOTH
await using var extend = await Coherence.CreateBuilder().UseExtend(args[0]).ConnectAsync();
#endif
#if GRPC || BOTH
await using var grpc = await Coherence.CreateBuilder().UseGrpc(new Uri(args[1])).ConnectAsync();
#endif
#if BOTH
await RoundTripAsync(extend, grpc);
await RoundTripAsync(grpc, extend);
await Stock.VerifyAsync(extend, grpc);
await Stock.VerifyAsync(grpc, extend);
Console.WriteLine("Verified a packaged processor, listener, query and aggregate in both directions.");
#elif EXTEND
await RoundTripAsync(extend, extend);
#elif GRPC
await RoundTripAsync(grpc, grpc);
await Stock.VerifyAsync(grpc, grpc);
await StandaloneParcel.VerifyAsync(new Uri(args[1]), args[2], args[3]);
#endif

// The same application method must compile and work with either provider alone.
static async Task RoundTripAsync(ICoherenceSession writer, ICoherenceSession reader)
{
    const string name = "provider-consumer";
    var key = Guid.NewGuid().ToString("N");
    var cache = await writer.GetCacheAsync<string, string?>(name);
    await cache.PutAsync(key, null);
    await cache.ReleaseAsync();
    await using var other = await reader.GetCacheAsync<string, string?>(name);
    try
    {
        if (await other.GetAsync(key) != new CacheValue<string?>(true, null))
        {
            throw new InvalidDataException("Release lost a mapped null.");
        }
        await other.PutAsync(key, "updated");
        var reopened = await writer.GetCacheAsync<string, string?>(name);
        if (await reopened.GetAsync(key) != new CacheValue<string?>(true, "updated"))
        {
            throw new InvalidDataException("Provider did not observe the update.");
        }
    }
    finally
    {
        await other.RemoveAsync(key);
    }
    if ((await other.GetAsync(key)).Found)
    {
        throw new InvalidDataException("Removal did not make the mapping absent.");
    }
}
#endif
