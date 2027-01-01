# Coherence.Client.Grpc

This experimental .NET 10 and 11 provider uses the same typed session and cache interfaces as `Coherence.Client.Extend`. Reference `Coherence.Client.Grpc` and use the address of a Coherence gRPC proxy. The example uses a local plaintext HTTP/2 test service.

```csharp
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Grpc;

await using var session = await Coherence.CreateBuilder()
    .UseGrpc(new Uri("http://127.0.0.1:18846"), options =>
    {
        options.Scope = "";
        options.RequestTimeout = TimeSpan.FromSeconds(15);
        options.HeartbeatInterval = TimeSpan.FromSeconds(30);
    })
    .ConnectAsync();

var orders = await session.GetCacheAsync<long, string>("orders");
await orders.PutAsync(42, "placed");
var entry = await orders.GetAsync(42);
if (entry.Found)
{
    Console.WriteLine(entry.Value);
}
await orders.RemoveAsync(42);
```

## Connection and cache lifetime

Each session opens one bidirectional `ProxyService.subChannel` and negotiates `CacheService` version 1 with POF and the configured scope. The client requires an acknowledged heartbeat at startup and continues to check the stream periodically. It never switches providers. A terminal stream failure fails pending calls. Open a new session after a disconnect.

The proxy owns cache IDs for the lifetime of the stream. Local release invalidates a typed handle and preserves the cache. Reacquiring the same name can reuse its ID. Dispose the session to close the stream and release the proxy's resources.

A missing mapping has `Found == false`. A stored null has `Found == true` and a null value. Cancellation or a deadline ends the local wait. If a put or remove loses its confirmation after dispatch, the client raises `UncertainMutationException` and never replays the request. Check the server state before deciding whether to write again.

## Scope of the proof

Use `GrpcOptions.PofConfiguration` to select a POF XML file or resource. Otherwise, each session takes a private snapshot of the application's registry. Register compatible types on Java and .NET. This preview still references the classic Coherence assembly for POF. Extracting standalone POF, reconnect policies, key association, authenticated deployments and broader NamedCache operations remain future work.

The repository's `tests/scripts/test-grpc-cache.py` exercises both runtimes against the active stable release and mainline. See `tests/GrpcFixture/README.md` for prerequisites and the protocol source pin.
