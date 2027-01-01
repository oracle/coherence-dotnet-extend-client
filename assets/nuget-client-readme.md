# Typed Coherence sessions for .NET

This development preview targets .NET 10 and 11. Reference `Coherence.Client.Extend` to bring in the shared API and the Extend provider. Use matching builds of the provider, `Coherence.Client` and `Coherence`. The provider uses request completion support added to the classic assembly alongside this preview.

```csharp
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;

await using var session = await Coherence.CreateBuilder()
    .UseExtend("coherence-cache-config.xml")
    .ConnectAsync();

var orders = await session.GetCacheAsync<long, string>("orders");
await orders.PutAsync(42L, "placed");
var entry = await orders.GetAsync(42L);
if (entry.Found)
{
    Console.WriteLine(entry.Value);
}
await orders.RemoveAsync(42L);
```

Use an Extend XML configuration mapping the cache to a `remote-cache-scheme`. A file path or an assembly resource URI is accepted. The session loads its own cache factory and connects to the proxy on first acquisition. Classic configuration supplies POF registrations and the proxy's connection and request timeouts. Set finite timeouts in the XML. Classic connection setup and shutdown still use synchronous APIs on background workers.

## Ownership

A session can open caches with different key and value types. Concurrent calls for the same name and types share a handle. Call `ReleaseAsync()` or dispose the handle before changing types. Release invalidates the shared handle for all its callers. After a disconnect, release the old handle before acquiring a new one. Session disposal releases all of its caches and services. Releasing a handle or closing a session leaves the data and other sessions intact.

## Results and cancellation

- A missing entry has `Found == false`. A stored null has `Found == true` and a null value. Use a nullable value type if null is a valid value. Incompatible values raise `InvalidCastException`.
- Pass a cancellation token as the final argument to bound a cache operation. An in-progress classic connection attempt may take until its configured connection timeout before cancellation is observed.
- If a dispatched put or remove loses confirmation, `UncertainMutationException` reports that the server may have applied the operation. Reconcile the outcome before retrying. The provider does not replay the write.

The classic synchronous `Tangosol.*` API remains available. This preview supports remote caches. Local caches, near caches, listeners, gRPC and Topics are outside this first typed API.
