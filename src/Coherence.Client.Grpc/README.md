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

Each session opens a bidirectional `ProxyService.subChannel` for caches and negotiates `CacheService` versions 1 through 2 with POF and the configured scope. The client requires an acknowledged heartbeat at startup and continues to check the stream periodically. It never switches providers. A terminal stream failure fails pending calls. A subsequent operation opens a replacement stream, negotiates the service again and acquires fresh cache IDs. Concurrent callers share this connection attempt. Cancelling one caller stops its wait. Disposing the session cancels the shared attempt. No operation is automatically resubmitted.

The proxy owns cache IDs for the lifetime of the stream. Local release invalidates a typed handle and preserves the cache. Reacquiring the same name can reuse its ID on that stream. `DestroyAsync()` requires a live binding and sends the current cache ID without reconnecting. After a confirmed destroy, a lost destroy confirmation or an explicit destruction event, release the old handle before reacquiring the cache. The new handle uses a fresh proxy ID. Dispose the session to close the stream and release the proxy's resources.

A missing mapping has `Found == false`. A stored null has `Found == true` and a null value. Cancellation or a deadline ends the local wait. If a put or remove loses its confirmation after dispatch, the client raises `UncertainMutationException` and never replays the request. Check the server state before deciding whether to write again.

## Topics

`GetTopicAsync<T>` negotiates `TopicService` v1 on a separate stream. It uses the session's endpoint, scope, TLS and POF settings. A proxy without this service can still serve cache requests. Each publisher and subscriber owns a separate stream and proxy ID. When the topic binding becomes inactive, reacquire it through the session. By default, dispose and reopen an interrupted subscriber. A durable reader can opt into bounded recovery on receive with `session.OpenRecoveringSubscriberAsync<T>`. No publish or commit is replayed.

The [shared Topics profile](../../tests/TopicInterop/README.md) uses a paged topic, explicit publication channels and either a durable named group or a private anonymous reader. Use `TopicSubscriberOptions` to select channels. The default reader uses simple delivery. Set `Mode = TopicSubscriberMode.Full` to initialize a direct channel reader and use position queries, peek, heartbeat and seek. Check `CanSeekAsync` for positions or `CanSeekByTimestampAsync` for publication times. A `DateTimeOffset` selects the first retained publication strictly after that instant, up to the observed tail. An empty receive returns immediately. Receiving advances the subscriber's cursor. Commit through the delivered element to record group progress. After an interrupted receive, reopen the subscriber to resume from the group's last committed position. If a publish or commit throws `UncertainTopicOperationException`, check whether the operation took effect before retrying.

```csharp
await using var topic = await session.GetTopicAsync<long>("prices");
await using var subscriber = await topic.CreateSubscriberAsync("analytics");
await using var publisher = await topic.CreatePublisherAsync();
var offer = await publisher.PublishAsync(9007199254740993L, channel: 0);
Console.WriteLine(offer.Status);
foreach (var element in await subscriber.ReceiveAsync(limit: 1))
{
    Console.WriteLine(element.Value);
    var progress = await element.CommitAsync();
    Console.WriteLine(progress.Status);
}
```

The internal bindings use [Coherence CE 26.10's TopicService schema](https://github.com/oracle/coherence/blob/23a7d3199a51e074e5507decc8b27b559fc86a4e/prj/coherence-grpc/src/main/proto/topic_service_messages_v1.proto). The C# namespace ends in `.Protocol.Topic` to keep the cache and topic response enums separate.

## TLS

For HTTPS, the default channel uses the platform trust store. Configure client certificates or a private trust store through `GrpcOptions.ConfigureTls`. The callback runs for each connection, including reconnects. Keep the certificates available for the session lifetime. With an application-provided client certificate and a trusted server chain, configure mutual TLS as follows.

```csharp
await using var session = await Coherence.CreateBuilder()
    .UseGrpc(new Uri("https://cache.example.com:1408"), options =>
    {
        options.ConfigureTls = tls =>
            tls.ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection
            {
                clientCertificate
            };
    })
    .ConnectAsync();
```

Specifying TLS options with an HTTP address fails before connecting.

## Provider coverage

| Operation | Typed Extend | Typed gRPC |
| --- | --- | --- |
| Ensure, get, put, remove, release, reacquire | Remote cache scheme | CacheService v1 |
| Bulk reads and writes | GetAll and PutAll | Bounded GetAll replies and PutAll completion |
| Per-entry expiry | Put expiry delay | Put TTL in milliseconds |
| Conditional add, update and removal | Single-key Invoke | Single-key Invoke with the same POF processor |
| Extract, increment and multiply | Present-filtered Invoke | Single-key Invoke with the same presence check |
| Process a collection of keys | InvokeAll with one response per distinct key | Invoke with a key collection and bounded result stream |
| Presence, stored nulls and evolvable POF | Supported | Supported |
| Recovery after a broken connection | Next call | Next call |
| Dispatched write without a reply | Uncertain outcome | Uncertain outcome |
| Clear and truncate | NamedCache clear, truncate from v6 | CacheService v1 clear and truncate |
| Explicit destruction | CacheService by name on the active connection | CacheService v1 by cache ID |
| Readiness and peer destruction | NamedCache v11 readiness and inferred closure | CacheService v1 readiness and explicit destroy event |
| Bounded entry queries | NamedCache query with a limit filter | QueryEntries with a limit filter |
| Partition selection | Outermost `InPartitions` for bounded queries and one-shot aggregates | Same Java partition mask over standalone POF |
| Unfiltered scans | NamedCache query with a partition cookie | PageOfEntries with a partition cookie |
| Add and remove indexes | NamedCache IndexRequest | CacheService Index |
| One-shot count and long sum | AggregateFilterRequest | CacheService Aggregate |
| Full entry subscriptions | NamedCache filter listener | CacheService v1 MapListener |
| Continuous count and long sum | NamedCache v13 | CacheService v2 |
| Tracing | Negotiated in Phase 2A | Outside this proof |
| Endpoint selection | Cache XML and discovery | Direct HTTP/2 address |

Use `RegisterContinuousAggregationAsync` with `ContinuousAggregations.Count()` or `ContinuousAggregations.LongSum()` from `Oracle.Coherence.Client.Processing`. A v1 connection rejects these calls locally. Storage members also need to support the definition. Equal definitions on the same cache share one registration across providers. Dispose a handle to stop using it locally. Only the owner should call `RemoveAsync` to remove it for everyone.

Use the shared `Oracle.Coherence.Client.Query` extensions for bounded queries, scans and indexes. `QueryOrderedAsync` sorts the complete bounded result in .NET. `ScanPagesAsync` uses one cache ID on one stream and checks the row limit before exposing each transfer. A disconnect stops the enumeration. Import `Oracle.Coherence.Client.Processing` to call `AggregateAsync(Aggregations.Count(), filter)` or `AggregateAsync(Aggregations.LongSum(), filter)` without a maintained registration.

### Query views

Import `Oracle.Coherence.Client.Views` to work with bounded snapshots.

To opt in to background refresh and bounded recovery, use `await using var view = await cache.OpenRecoveringQueryAsync(filter, maxResults: 100, maxRecoveries: 3)`. During refresh or reconnect, `view.IsReady` is false and `await view.GetSnapshotAsync(token)` waits for a fresh complete result. After a broken stream, the replacement listener must be acknowledged before the new query. No mutation or event is replayed. Observe `view.Completion` for terminal errors.

Use `WatchQueryAsync` to refresh on demand. A new enumeration subscribes before its first query. Later reads coalesce changes and refresh the full result. Any cache change can trigger a refresh. Supply a local comparison to order the rows. After a listener gap, discard the old result and enumerate again.

### Entry events

Import `Oracle.Coherence.Client.Events` and use `await using var changes = await cache.SubscribeAsync()` followed by `await foreach (var change in changes.ReadAllAsync(token))`. The active handle shares one remote all-entry listener. Each reader has its own bounded queue. The last disposal waits for the server's removal acknowledgement. After overflow, disconnect, truncate or destroy, the reader fails with `IOException`. Rebuild any dependent state and subscribe again explicitly. Chain `ForKey(key)` or `SelectTransitions((key, value) => ...)` on `ReadAllAsync(token)` for local selection. Every incoming change still counts toward the buffer limit. Replay and server-side selection of ongoing changes remain outside this preview.

For one initial server observation, use `await using var item = await cache.SubscribePrimedKeyAsync(key)`. The full listener is active before a temporary CacheService connection requests a priming key listener. The connection uses the same scope, POF settings and TLS setup, then closes once the add is acknowledged and a matching priming event arrives. `item.Initial` is null when the event carries no value bytes and cannot establish presence. An encoded POF null is a present mapping. `item.ReadAllAsync(token)` selects ordinary changes for that serialized key. These changes can overlap the initial observation. There is no atomic ordering boundary between connections.

## POF models

By default, a session creates an independent scalar context from `Coherence.Pof`. A gRPC-only application needs neither the classic client nor the Extend provider. For an application model, build a context with the same type IDs as the Java peer. For example, given an instrumented Java hierarchy and the corresponding C# classes generated with `--standalone`, register each known level.

```csharp
using Oracle.Coherence.Pof;

var models = PofContext.CreateBuilder()
    .RegisterPortableType<Asset>()
    .RegisterPortableType<Parcel>()
    .Build();

await using var session = await Coherence.CreateBuilder()
    .UseGrpc(new Uri("https://cache.example.com:1408"), options => options.PofContext = models)
    .ConnectAsync();
```

When updating a newer model, edit the object returned by the cache to preserve unknown fields and hierarchy levels. The standalone codec supports scalars, registered models, object arrays, lists and non-uniform `PofMap` values with nullable scalar keys. It can preserve unknown wire data without interpreting it.

For existing classic models, reference `Coherence.Client.Extend` as well and set `GrpcOptions.PofConfiguration` to your POF XML file or resource. Only this explicit option loads the classic adapter. The transport remains gRPC. Applications that previously relied on automatic discovery of their classic registry must now select that XML explicitly. Supplying both options fails during configuration. Requesting XML without the adapter fails before opening a connection.

## Scope of the proof

Endpoint discovery, key association, application authentication and broader NamedCache operations remain future work.

The repository's `tests/scripts/test-grpc-cache.py` exercises both runtimes against the active stable release and mainline. See `tests/GrpcFixture/README.md` for prerequisites and the protocol source pin.
