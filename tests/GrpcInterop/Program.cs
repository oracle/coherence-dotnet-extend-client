/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using System.Net.Sockets;
using Grpc.Core;
using GrpcInterop;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Run.Xml;

if (args is ["certificates", var output])
{
    MutualTls.CreateCertificates(output);
    return;
}
if (args is ["tls", var certs])
{
    await MutualTls.VerifyAsync(certs);
    return;
}

var endpoint = new UriBuilder(Uri.UriSchemeHttp, IPAddress.Loopback.ToString(), 18846).Uri;
const string path = "tests/GrpcInterop/extend.xml";
if (args is ["no-grpc-proxy"])
{
    // The resolver checked that this release has no published gRPC proxy.
    // Prove the same member is live before and after the failed connection.
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = deadline.Token;
    await using var session = await Coherence.CreateBuilder().UseExtend(path).ConnectAsync(token);
    var cache = await session.GetCacheAsync<string, string>("grpc-proof", token);
    string key = Guid.NewGuid().ToString();
    await cache.PutAsync(key, "extend", token);
    try
    {
        await using var unexpected = await Coherence.CreateBuilder().UseGrpc(endpoint).ConnectAsync(token);
        throw new InvalidDataException("A server without the gRPC proxy accepted a gRPC connection.");
    }
    catch (RpcException e) when (e.StatusCode == StatusCode.Unavailable)
    {
        Check((await cache.GetAsync(key, token)).Value == "extend", "The Extend control lost its mapping.");
        await cache.RemoveAsync(key, token);
        Console.WriteLine("Verified unavailable gRPC without fallback and a live Extend cache.");
    }
    return;
}

FragmentFrames.Verify();
await GrpcTopicChecks.RunAsync();
if (args is ["fragment-frames"])
{
    return;
}

try
{
    Coherence.CreateBuilder().UseGrpc(endpoint, o => o.ConfigureTls = _ => { });
    throw new InvalidDataException("TLS options were ignored for an HTTP endpoint.");
}
catch (ArgumentException e) when (e.ParamName == "endpoint")
{
    Console.WriteLine("Rejected TLS options on a plaintext endpoint.");
}

int expectedVersion = args switch
{
    [_, _, "1"] => 1,
    [_, _, "2"] or [_, _] => 2,
    _ => throw new ArgumentException("Expected input, output and CacheService version (1 or 2).")
};
var init = GrpcProvider.CreateInit("", TimeSpan.FromSeconds(1));
var timeout = TimeSpan.FromSeconds(10);
await ImmediateRejection.VerifyAsync(endpoint, init, timeout);
await using (var connection = await GrpcConnection.ConnectAsync(endpoint, init, timeout, default))
{
    var info = connection.Negotiated;
    Check(info.ProtocolVersion == expectedVersion && !info.Uuid.IsEmpty,
        $"Expected CacheService v{expectedVersion} with a UUID, negotiated v{info.ProtocolVersion} on {info.Version}.");
    Console.WriteLine($"{Environment.Version} negotiated CacheService {info.ProtocolVersion} with CE {info.Version}");
    try
    {
        await connection.RequestAsync(new NamedCacheRequest
        {
            Type = NamedCacheRequestType.Get, CacheId = -1
        }, default);
        throw new InvalidDataException("A request for an unknown cache succeeded.");
    }
    catch (InvalidOperationException e)
    {
        Console.WriteLine($"Rejected unknown cache ID: {e.Message}");
    }
    var ensured = await connection.RequestAsync(new NamedCacheRequest
    {
        Type = NamedCacheRequestType.EnsureCache,
        Message = Google.Protobuf.WellKnownTypes.Any.Pack(new EnsureCacheRequest { Cache = "grpc-proof" })
    }, default);
    try
    {
        await connection.RequestAsync(new NamedCacheRequest
        {
            Type = NamedCacheRequestType.Unknown, CacheId = ensured.CacheId
        }, default);
        throw new InvalidDataException("An unsupported cache operation succeeded.");
    }
    catch (InvalidOperationException)
    {
        Console.WriteLine("Rejected unsupported cache operation.");
    }
    await connection.PingAsync(default);
}

// Pin a separate, genuine v1 stream on the same proxy. Neither query nor
// mutation can dispatch operation 29 on this connection.
var legacy = init.Clone();
legacy.ProtocolVersion = 1;
await using (var v1 = await GrpcConnection.ConnectAsync(endpoint, legacy, timeout, default))
{
    Check(v1.Negotiated.ProtocolVersion == 1, "Expected CacheService v1");
    int id = await v1.EnsureAsync("grpc-proof", default);
    var request = new NamedCacheRequest { CacheId = id, Type = NamedCacheRequestType.ContinuousAggregation };
    foreach (bool query in new[] { true, false })
    {
        try
        {
            if (query)
            {
                await v1.RequestAsync(request, default);
            }
            else
            {
                await v1.RequestBatchAsync(request, 0, default, "grpc-proof");
            }
            throw new InvalidDataException("A v2 operation was accepted on a v1 connection.");
        }
        catch (NotSupportedException)
        {
            // Local version rejection leaves the stream usable.
        }
    }
    var ready = await v1.RequestAsync(new NamedCacheRequest
        { CacheId = id, Type = NamedCacheRequestType.IsReady }, default);
    Check(ready.Message.Unpack<Google.Protobuf.WellKnownTypes.BoolValue>().Value, "v1 readiness failed");
    Console.WriteLine("Verified CacheService v1 readiness and rejected continuous aggregation.");
}

foreach (string reason in new[] { "protocol", "version" })
{
    var unsupported = init.Clone();
    if (reason == "protocol")
    {
        unsupported.Protocol = "UnsupportedProtocol";
    }
    else
    {
        unsupported.ProtocolVersion = unsupported.SupportedProtocolVersion = int.MaxValue;
    }
    try
    {
        await using var rejected = await GrpcConnection.ConnectAsync(endpoint, unsupported, timeout, default);
        throw new InvalidDataException($"An unsupported {reason} was accepted.");
    }
    catch (RpcException e) when (e.StatusCode == StatusCode.FailedPrecondition)
    {
        Console.WriteLine($"Rejected unsupported {reason}.");
    }
}

using var pof = File.OpenText("tests/GrpcInterop/pof.xml");
ConfigurablePofContext.DefaultPofConfig = XmlHelper.LoadXml(pof);
using var config = File.OpenText(path);
CacheFactory.Configure(XmlHelper.LoadXml(config), null);
try
{
    const string name = "grpc-proof";
    using var classic = CacheFactory.GetCache(name);
    string key = Guid.NewGuid().ToString();
    try
    {
        // Keep the port reserved but do not listen. A working classic proxy is
        // available, so an implicit fallback would incorrectly succeed here.
        using (var unused = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            unused.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            try
            {
                var port = ((IPEndPoint)unused.LocalEndPoint!).Port;
                var unavailable = new UriBuilder(Uri.UriSchemeHttps, IPAddress.Loopback.ToString(), port).Uri;
                await using var fallback = await Coherence.CreateBuilder().UseGrpc(unavailable).ConnectAsync();
                throw new InvalidDataException("The client connected despite an unavailable gRPC proxy.");
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Unavailable)
            {
                Console.WriteLine("Unavailable gRPC endpoint failed without fallback.");
            }
        }
        await VerifyCacheLifecycleAsync(endpoint, init, timeout);
        classic[key] = "classic";
        await using var extend = await Coherence.CreateBuilder().UseExtend(path).ConnectAsync();
        await using (var grpc = await Coherence.CreateBuilder().UseGrpc(endpoint).ConnectAsync())
        {
            await ClientChecks.CacheEventChecks.VerifyAsync(grpc, extend);
            await ClientChecks.CacheEventChecks.VerifyAsync(extend, grpc);
            await CacheMaintenance.VerifyAsync(grpc, extend);
            await CacheMaintenance.VerifyAsync(extend, grpc);
            await using (var xmlSession = await Coherence.CreateBuilder()
                .UseGrpc(endpoint, o => o.PofConfiguration = "tests/GrpcInterop/pof.xml").ConnectAsync())
            {
                await RoundTripParcel(extend, xmlSession, args[0], args[1]);
            }
            await CheckBatchAsync(extend, grpc);
            await CheckBatchAsync(grpc, extend);
            await CheckConditionalAsync(extend, grpc);
            await CheckConditionalAsync(grpc, extend);
            await CheckAggregationAsync(grpc, extend, expectedVersion);
            await Tangosol.Client.ProcessorChecks.VerifyAsync(extend, grpc);
            Console.WriteLine("Verified single-key POF processors across providers.");
            await Tangosol.Client.ProcessorChecks.VerifyBatchAsync(extend, grpc);
            await FragmentProjection.VerifyAsync(extend, grpc);
            await CacheQueryInterop.VerifyAsync(extend, grpc);
            await Update(extend, name, key, "classic", "extend");
            await Update(grpc, name, key, "extend", "grpc");
            Check("grpc".Equals(classic[key]), "Classic client did not see the gRPC write");
            var remote = await grpc.GetCacheAsync<string, string?>(name);
            var typed = await extend.GetCacheAsync<string, string?>(name);
            await remote.PutAsync(key, null);
            Check(await typed.GetAsync(key) == new CacheValue<string?>(true, null), "Extend lost a null");
            Check(await remote.GetAsync(key) == new CacheValue<string?>(true, null), "gRPC lost a null");
            await typed.RemoveAsync(key);
            Check(!(await remote.GetAsync(key)).Found, "gRPC missed a removal");
            await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
            {
                string item = key + i;
                await remote.PutAsync(item, item);
                Check((await remote.GetAsync(item)).Value == item, "Mismatched request ID");
                await remote.RemoveAsync(item);
                Check(!(await typed.GetAsync(item)).Found, "Extend missed the gRPC removal");
            }));
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            try
            {
                await remote.PutAsync(key, "cancelled", cancelled.Token);
                throw new InvalidDataException("A pre-cancelled mutation succeeded.");
            }
            catch (OperationCanceledException)
            {
                Check(!(await typed.GetAsync(key)).Found, "A pre-cancelled mutation reached storage");
            }
            await remote.PutAsync(key, "survived");
        }
        Check("survived".Equals(classic[key]), "Closing gRPC affected the classic consumer");
        await Update(extend, name, key, "survived", "complete");
        Console.WriteLine("Classic, typed Extend and gRPC shared POF data and closed independently.");
    }
    finally
    {
        classic.Remove(key);
    }
}
finally
{
    CacheFactory.Shutdown();
}

static async Task CheckAggregationAsync(ICoherenceSession grpc, ICoherenceSession extend, int version)
{
    string name = $"grpc-aggregate-{Guid.NewGuid():N}";
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = limit.Token;
    var cache = await grpc.GetCacheAsync<int, long>(name, token);
    var peer = await extend.GetCacheAsync<int, long>(name, token);
    await peer.PutAsync(1, 10, token);
    if (version == 1)
    {
        try
        {
            await using var unexpected = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count(), token);
            throw new InvalidDataException("A v1 cache accepted a continuous aggregation.");
        }
        catch (NotSupportedException)
        {
            Check(await cache.IsReadyAsync(token) && (await cache.GetAsync(1, token)).Value == 10,
                "The v1 cache became unusable after rejecting continuous aggregation.");
            await cache.RemoveAsync(1, token);
            Console.WriteLine("Verified typed CacheService v1 rejection with readiness and cache access intact.");
            return;
        }
    }
    await using var count = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.Count(), token);
    await using var sum = await cache.RegisterContinuousAggregationAsync(ContinuousAggregations.LongSum(), token);
    try
    {
        await using var shared = await peer.RegisterContinuousAggregationAsync(ContinuousAggregations.Count(), token);
        Check(await count.AggregateAsync(token) == 1 && await sum.AggregateAsync(token) == 10, "Wrong initial aggregate");
        await cache.PutAsync(2, 20, token);
        Check(await shared.AggregateAsync(token) == 2, "Extend missed a gRPC update");
        await shared.DisposeAsync();
        await peer.PutAsync(1, 15, token);
        Check(await count.AggregateAsync(token) == 2 && await sum.AggregateAsync(token) == 35, "Wrong updated aggregate");
        await peer.RemoveAsync(1, token);
        await cache.RemoveAsync(2, token);
        Check(await count.AggregateAsync(token) == 0 && await sum.AggregateAsync(token) == null, "Wrong empty aggregate");
    }
    finally
    {
        await sum.RemoveAsync(token);
        await count.RemoveAsync(token);
    }
    Console.WriteLine("Verified CacheService v2 continuous count and sum with an Extend peer.");
}

static async Task CheckConditionalAsync(ICoherenceSession writer, ICoherenceSession reader)
{
    const string name = "grpc-conditional";
    var cache = await writer.GetCacheAsync<string, string?>(name);
    var peer = await reader.GetCacheAsync<string, string?>(name);
    string key = Guid.NewGuid().ToString();
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = limit.Token;
    try
    {
        Check(!await cache.TryRemoveAsync(key, null, token), "Removed an absent mapping");
        Check(!await cache.TryUpdateAsync(key, "invalid", null, token), "Updated an absent mapping");
        Check(await cache.TryAddAsync(key, null, token), "Failed to insert null");
        Check(!await peer.TryAddAsync(key, "invalid", token), "Overwrote a present null");
        Check(await peer.GetAsync(key, token) == new CacheValue<string?>(true, null), "Lost a present null");
        var race = await Task.WhenAll(cache.TryUpdateAsync(key, "first", null, token),
            peer.TryUpdateAsync(key, "second", null, token));
        Check(race[0] != race[1], "Concurrent updates did not have a single winner");
        string winner = race[0] ? "first" : "second";
        Check(!await cache.TryRemoveAsync(key, null, token), "Removed a different value");
        Check(await cache.TryUpdateAsync(key, null, winner, token), "Failed to update to null");
        Check(await cache.TryRemoveAsync(key, null, token), "Failed to remove present null");
        Check(!(await peer.GetAsync(key, token)).Found, "Peer missed conditional removal");
        Console.WriteLine("Verified atomic conditional writes, present null and a cross-provider race.");
    }
    finally
    {
        await cache.RemoveAsync(key);
    }
}

static async Task CheckBatchAsync(ICoherenceSession writer, ICoherenceSession reader)
{
    string name = "grpc-batch-" + Guid.NewGuid().ToString("N");
    var source = await writer.GetCacheAsync<int, string?>(name);
    var peer = await reader.GetCacheAsync<int, string?>(name);
    using var classic = CacheFactory.GetCache(name);
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = limit.Token;
    try
    {
        var entries = Enumerable.Range(1, 24).ToDictionary(i => i, i => i == 1 ? null : i.ToString());
        await source.PutAllAsync(entries, token);
        Check(classic.Contains(1) && classic[1] == null, "The bulk write lost a null");
        var keys = entries.Keys.Append(1).Append(99).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            var result = await peer.GetAllAsync(keys, token);
            Check(result.Count == entries.Count && entries.All(e => result[e.Key] == e.Value),
                "Incomplete or miscorrelated GetAll");
            Check(!result.ContainsKey(99), "GetAll returned an absent key");
        }));
        Check((await peer.GetAllAsync(new[] { 99 }, token)).Count == 0, "Expected no GetAll frames");
        await source.PutWithExpiryAsync(99, "short", TimeSpan.FromSeconds(1), token);
        Check((await peer.GetAsync(99, token)).Value == "short", "Missing expiring entry");
        while ((await peer.GetAsync(99, token)).Found)
        {
            await Task.Delay(50, token);
        }
        await source.PutWithExpiryAsync(99, "keep", Timeout.InfiniteTimeSpan, token);
        Check((await peer.GetAsync(99, token)).Value == "keep", "Missing non-expiring entry");
        Console.WriteLine("Verified cross-provider bulk presence, concurrent reads and server expiry.");
    }
    finally
    {
        classic.Clear();
    }
}

static async Task VerifyCacheLifecycleAsync(Uri endpoint, InitRequest init, TimeSpan timeout)
{
    // Exercise the provider directly so this fixture also runs before the
    // shared readiness API from the parallel Extend change is available.
    const string name = "grpc-lifecycle";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = deadline.Token;
    Task<GrpcConnection> Open(CancellationToken ct) => GrpcConnection.ConnectAsync(endpoint, init, timeout, ct);
    await using var session = await GrpcProvider.OpenSessionAsync(Open, token);
    var first = await session.AcquireAsync(name, token);
    var cache = session.CreateCache(name, first);
    Check(await cache.IsReadyAsync(token) && cache.IsDestroyed == false, "Expected a ready gRPC cache");
    CacheFactory.DestroyCache(CacheFactory.GetCache(name));
    while (cache.IsDestroyed != true)
    {
        await Task.Delay(20, token);
    }
    try
    {
        await cache.GetAsync("old", token);
        throw new InvalidDataException("A destroyed handle remained usable.");
    }
    catch (InvalidOperationException)
    {
        Check(cache.IsDestroyed == true, "Lost the destruction event");
    }
    await cache.DisposeAsync();
    var next = await session.AcquireAsync(name, token);
    var replacement = session.CreateCache(name, next);
    Check(next.Id != first.Id && await replacement.IsReadyAsync(token), "Reused a destroyed proxy");
    await replacement.DisposeAsync();
    Console.WriteLine("Verified gRPC readiness, destruction and reacquisition.");
}

static async Task RoundTripParcel(ICoherenceSession extend, ICoherenceSession grpc, string input, string output)
{
    // The Java model has a newer base, an intermediate class, a newer leaf
    // and a nested record. All three .NET clients only know the old hierarchy.
    var context = new ConfigurablePofContext();
    using var reader = new DataReader(File.OpenRead(input));
    var parcel = (Model.Parcel)context.Deserialize(reader);
    const string name = "grpc-parcels";
    using var classic = CacheFactory.GetCache(name);
    var key = new Model.Asset { Name = "shipment", Number = 9000000001L };
    try
    {
        classic[key] = parcel;
        var first = await extend.GetCacheAsync<Model.Asset, Model.Parcel>(name);
        var second = await grpc.GetCacheAsync<Model.Asset, Model.Parcel>(name);
        var item = (await first.GetAsync(key)).Value ?? throw new InvalidDataException("Missing classic parcel");
        item.Name = "updated";
        await first.PutAsync(key, item);
        var changed = (await second.GetAsync(key)).Value ?? throw new InvalidDataException("Missing Extend parcel");
        Check(changed.Name == "updated", "Lost the base update");
        var sameKey = new Model.Asset { Name = key.Name, Number = key.Number };
        foreach (var cache in new[] { first, second })
        {
            var current = await cache.InvokeAsync(sameKey, Processors.Extract(Extractors.Identity<Model.Parcel>()));
            Check(current.Found && current.Value?.Name == "updated", "Processor lost the composite key or parcel");
            var parcels = await cache.InvokeAllAsync([key, sameKey], Processors.Extract(Extractors.Identity<Model.Parcel>()));
            Check(ReferenceEquals(key, parcels.Keys.Single()) && parcels[key].Name == "updated",
                "Processor batch lost the original composite key or parcel");
            var row = (await cache.QueryAsync(Filters.Always<Model.Parcel>(), 1)).Single();
            Check(row.Key.Number == key.Number && row.Key.Name == key.Name && row.Value.Name == "updated",
                "A query lost the composite key or generated model");
            var batch = await cache.GetAllAsync(new[] { key, sameKey });
            Check(ReferenceEquals(key, batch.Keys.Single()) && batch[key].Name == "updated",
                "Lost the original composite key or portable value");
            try
            {
                await cache.PutAllAsync(new Dictionary<Model.Asset, Model.Parcel>
                {
                    [key] = changed, [sameKey] = changed
                });
                throw new InvalidDataException("A bulk write accepted duplicate serialized keys.");
            }
            catch (ArgumentException)
            {
                // Two CLR references can identify a single Java mapping.
            }
        }
        changed.Weight = 29;
        await second.PutAsync(key, changed);
        var result = classic[key] as Model.Parcel ?? throw new InvalidDataException("Missing gRPC parcel");
        Check(result.Weight == 29, "Lost the leaf update");
        using var writer = new DataWriter(File.Create(output));
        context.Serialize(writer, result);
    }
    finally
    {
        classic.Remove(key);
    }
}

static async Task Update(ICoherenceSession session, string name, string key, string expected, string value)
{
    var cache = await session.GetCacheAsync<string, string?>(name);
    Check((await cache.GetAsync(key)).Value == expected, $"Expected {expected} from {name}");
    await cache.PutAsync(key, value);
    await cache.ReleaseAsync();
    var replacement = await session.GetCacheAsync<string, string?>(name);
    Check((await replacement.GetAsync(key)).Value == value, "Release lost a mapping");
}

static void Check(bool condition, string reason)
{
    if (!condition)
    {
        throw new InvalidDataException(reason);
    }
}
