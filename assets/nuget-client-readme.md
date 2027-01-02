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

Use an Extend XML configuration mapping the cache to a `remote-cache-scheme`. A file path or an assembly resource URI is accepted. The session loads its own cache factory and connects to the proxy on first acquisition. Set finite connection and request timeouts in the XML. When using a scope, configure NameService discovery and an unqualified proxy name. The client prefixes the proxy name once.

## Bulk operations and expiry

```csharp
await orders.PutAllAsync(new Dictionary<long, string> { [1] = "paid", [2] = "placed" });
var found = await orders.GetAllAsync(new long[] { 1, 2, 3 });
await orders.PutWithExpiryAsync(2, "pending", TimeSpan.FromMinutes(15));
```

Both providers send one request per nonempty batch. `GetAllAsync` returns the original keys for found entries, including mappings to null. Missing keys are omitted. For repeated serialized keys a read returns the first key object. Bulk writes reject duplicate serialized keys before dispatch. Use a stable key type whose equality matches its serialized identity. Choose a bounded batch size because each provider buffers results until completion.

`PutAllAsync` uses the cache default expiry. A bulk write is not transactional. If it loses confirmation, check each mapping before deciding whether to retry. The client never replays a dispatched write automatically.

`PutWithExpiryAsync` sets a server-side lifetime for one entry. Positive times round up to milliseconds. `TimeSpan.Zero` selects the configured default and `Timeout.InfiniteTimeSpan` requests no expiration. Other negative values raise `ArgumentOutOfRangeException`. A cancellation token controls the local wait independently of the entry lifetime.

## Conditional writes

```csharp
bool created = await orders.TryAddAsync(42L, "placed");
bool paid = await orders.TryUpdateAsync(42L, newValue: "paid", comparisonValue: "placed");
bool removed = await orders.TryRemoveAsync(42L, comparisonValue: "paid");
```

Each call runs a single entry processor on the server. `TryAddAsync` requires an absent key. A stored null counts as present and can be matched by passing null as the comparison value to `TryUpdateAsync` or `TryRemoveAsync`. Comparisons use the server's equality semantics for the deserialized values. Use types with a suitable Java equality implementation.

A failed precondition returns `false`. A server rejection raises an error. A lost confirmation raises `UncertainMutationException`. Reconcile the current state before deciding whether to retry.

## Session POF registrations

The gRPC provider uses `Coherence.Pof` directly. Pass a standalone registry through `GrpcOptions.PofContext`, or install `Coherence.Client.Extend` and explicitly set `GrpcOptions.PofConfiguration` to use legacy XML models. Select only one option. The gRPC transport is the same in either case.

Each Extend session builds a private copy of the application's POF configuration at connection time. To replace that configuration, supply a POF XML resource with `UsePof`. Include the Coherence system types in your resource. You can also add individual types to the registry.

```csharp
await using var session = await Coherence.CreateBuilder()
    .UseExtend("coherence-cache-config.xml", options => options
        .UsePof("pof-config.xml")
        .RegisterPof<Customer>(9100)
        .RegisterPortableType<Parcel>())
    .ConnectAsync();
```

Use `RegisterPof<T>(id)` for a classic `IPortableObject`. Use `RegisterPortableType<T>()` for a generated evolvable hierarchy. The latter registers the annotated base classes, each with its own type ID and version. Register separate referenced classes too. Each registry must assign a unique ID to each model. The same wire ID can map to different compatible CLR classes in different sessions. The options callback runs once during builder setup.

See the [Java portable type generator](https://github.com/oracle/coherence-dotnet-extend-client/tree/main/tools/portable-type) for generating matching C# models from instrumented Java classes.

## Ownership

A session can open caches with different key and value types. Concurrent calls for the same name and types share a handle. Call `ReleaseAsync()` or dispose the handle before changing types. Release invalidates the shared handle for all its callers. After a disconnect, the next operation on a live handle can reconnect. Concurrent callers share the reconnect attempt. A request already dispatched on the previous connection completes on that connection or fails. Session disposal releases all of its caches and services. Releasing a handle or closing a session leaves the data and other sessions intact.

## Extend trace propagation

Start a W3C `System.Diagnostics.Activity` before opening a cache or issuing a request. Extend passes its `traceparent` and optional `tracestate` to Java on CacheService v2 and NamedCache v12 or later. Extend never forwards baggage or hierarchical IDs. With no current W3C activity, it omits the trace fields. Older negotiated protocols retain their original wire format, including after a reconnect.

Java needs tracing enabled with the W3C Trace Context propagator to correlate spans. Classic Extend listeners receive an activity scoped to the incoming event, including on the queued dispatch thread. The .NET client does not install an exporter or change your tracing configuration.

## Readiness and cache lifetime

Use `await orders.IsReadyAsync(cancellationToken)` to ask whether the cache can serve requests. A running proxy can return `false` while the cluster has no storage members. Readiness requires Extend NamedCache version 11 or gRPC CacheService version 1. An older Extend proxy raises `NotSupportedException` before any readiness request goes on the wire. The provider checks the version negotiated on each new connection. Treat transport errors and cancellation separately from a `false` response.

The following properties read local state without connecting to a server.

- `IsReleased` becomes true on handle release or session disposal.
- `IsDestroyed` is nullable. Extend reports `false` on an open cache channel. It infers `true` when the proxy closes that channel without a cause while the connection is still live. Extend carries no explicit destruction flag, so another graceful peer closure of the cache channel is indistinguishable from destruction. A close with an error, a dropped connection, a failed reconnect or a local release alone leaves the state unknown (`null`).

If the proxy reports destruction, operations on that handle throw `InvalidOperationException`. To allow creation of a new cache with the same name, explicitly release the old handle and call `GetCacheAsync` again.

## Listening for entry changes

Import `Oracle.Coherence.Client.Events` and call `SubscribeAsync` on a typed Extend or gRPC cache.

```csharp
await using var subscription = await orders.SubscribeAsync(capacity: 256, cancellationToken: cancellationToken);
await foreach (var change in subscription.ReadAllAsync(cancellationToken))
{
    Console.WriteLine($"{change.Kind} {change.Key} was {change.OldValue.Value}, now {change.NewValue.Value}");
}
```

Registration waits for the server to acknowledge the first listener on the handle. Each subscription receives full entry changes in proxy arrival order. `OldValue.Found` is false for inserts and `NewValue.Found` is false for deletes. These flags distinguish a missing mapping from a stored null or zero. `IsSynthetic` and `IsExpired` reflect the flags supplied by the server. The remote listener receives all entries. Ordinary subscriptions deliver no initial observation or replay.

Use one reader per subscription. Cancelling a read leaves its subscription active. Always dispose the subscription when finished. Disposing the last subscriber waits for removal on a live connection. Releasing the handle ends its subscriptions. Closing the session retires the connection and cancels any pending listener acknowledgements.

A slow reader has its own bounded queue. Overflow fails only that subscription. Losing the connection, destroying the cache or truncating it fails the affected subscriptions. In each case `ReadAllAsync` and `Completion` report an `IOException` and discard unread events. Subscribe again explicitly and rebuild dependent state after a gap. A subsequent cache operation can reconnect without restoring a listener. An unconfirmed listener change retires the Extend cache channel or the gRPC session stream to prevent a stale registration from reaching a replacement subscriber.

### Priming a single key

Use `SubscribePrimedKeyAsync` to request an initial observation and receive ordinary changes for one serialized key.

```csharp
await using var order = await orders.SubscribePrimedKeyAsync(
    42L, capacity: 256, cancellationToken: cancellationToken);

if (order.Initial is { Found: true } initial)
{
    Console.WriteLine(initial.Value ?? "Stored null");
}
else
{
    Console.WriteLine("The priming event did not establish presence.");
}

await foreach (var change in order.ReadAllAsync(cancellationToken))
{
    Console.WriteLine($"{change.Kind} from {change.OldValue.Value} to {change.NewValue.Value}");
}
```

`Initial` holds the value from the server's priming notification. An encoded POF null is a present mapping. When a notification carries no value bytes, `Initial` is null and presence is unknown. Use `GetAsync` if you need a fresh presence check. It can observe a later state.

The client first joins the acknowledged full listener, then requests a single priming event on a temporary Extend cache channel or gRPC connection. Opening requires both the key acknowledgement and a matching server priming notification. The temporary registration closes after the observation. This keeps full old and new values available to sibling listeners. Extend requires NamedCache protocol 7 or later to identify priming replies.

All cache changes count toward this subscriber's bounded buffer. The reader selects the serialized key before decoding ordinary events. Changes concurrent with registration can overlap or precede the observation. There is no shared ordering boundary between the two registrations. After a gap, dispose the subscriber and open another one explicitly. Priming supplies no replay, multi-key snapshot or atomic handoff.

### Selecting keys and changes in filter membership

Use `ForKey` and `SelectTransitions` together or independently. For example, watch order 42 as it enters or leaves the paid set.

```csharp
await using var changes = await orders.SubscribeAsync(cancellationToken: cancellationToken);
var paidChanges = changes.ReadAllAsync(cancellationToken)
    .ForKey(42L)
    .SelectTransitions((key, status) => status == "paid");

await foreach (var transition in paidChanges)
{
    Console.WriteLine($"{transition.Change.Key} {transition.Kind} ({transition.Change.Kind})");
}
```

The predicate runs when the reader advances, once per present mapping, old value first. It receives stored nulls and defaults. Missing mappings never match.

| OldMatches | NewMatches | Result |
| --- | --- | --- |
| false | true | `Entered` |
| true | true | `Within` |
| true | false | `Left` |
| false | false | No output |

`Change` retains the original entry event, including expiry and both values. There is no initial event for an existing key. `ForKey` uses default .NET equality unless you supply an `IEqualityComparer<TKey>`. Use equality consistent with the cache's keys.

Both operators run locally after decoding. Every incoming change counts against the subscription's capacity, even when the selection excludes it. A comparer or predicate exception ends that enumeration and passes through to the reader. Dispose the subscription and rebuild dependent state if a change could have been missed.

### Caching reads locally

Import `Oracle.Coherence.Client.Views` to open a near cache for a typed handle.

```csharp
await using var near = await orders.OpenNearCacheAsync(capacity: 512, eventCapacity: 1024);
var order = await near.GetAsync(42L);
// Write through the remote handle. Evict explicitly for an immediate local read-back.
await orders.RemoveAsync(42L);
near.Invalidate(42L);
```

Opening a near cache waits for the entry listener. Reads retain present values, including nulls, and evict the least recently used entry at capacity. The bound includes pending fills. Use immutable keys whose default equality matches their POF identity and treat cached objects as immutable. Repeated reads may return the same object.

An update, removal or expiry invalidates the local entry. A hit may briefly lag a remote write while an event is in transit. A read already in progress may return its original result, but an invalidated read cannot repopulate the cache. Use the remote handle for reads that must go directly to the server.

If the listener loses events, the near cache clears its entries, faults `Completion` and refuses further reads. Dispose it and open a fresh one to resume. Disposal leaves the remote handle usable.

## Clearing, truncating and destroying a cache

Both providers support three explicit cluster-wide operations. Use them only when you own the data and have coordinated with other clients.

| Method | Effect |
| --- | --- |
| `ClearAsync()` | Remove all entries with normal removal notifications. |
| `TruncateAsync()` | Empty the cache without per-entry removal notifications. Extend requires NamedCache v6 or later. |
| `DestroyAsync()` | Destroy the cache and invalidate all handles to it. Release your handle before opening a replacement. |

Destroy requires a live cache binding and never reconnects to find another one. Extend addresses destruction by name on the current CacheService connection. Callers must prevent other sessions from destroying and recreating that name concurrently. A confirmed destroy sets `IsDestroyed` to true. A lost confirmation after dispatch raises `UncertainMutationException` for all three methods. Reconcile the outcome before retrying. After an uncertain destroy, the handle refuses further operations even if no destruction event has arrived.

## Queries, aggregations and indexes

Filters in `Oracle.Coherence.Client.Query` are reusable across Extend and gRPC. The server evaluates them for both entry queries and one-shot aggregations. Import `Oracle.Coherence.Client.Processing` for `Aggregations.Count()` and `Aggregations.LongSum()`. Count includes stored nulls. LongSum returns a nullable 64-bit integer.

```csharp
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Client.Processing;

var amounts = await session.GetCacheAsync<string, long>("amounts");
var value = Extractors.Identity<long>();
var range = value.AtLeast(100).And(value.LessThan(500));
int count = await amounts.AggregateAsync(Aggregations.Count(), range);
long? total = await amounts.AggregateAsync(Aggregations.LongSum(), range);
var matches = await amounts.QueryOrderedAsync(range, 1000,
    (left, right) => right.Value.CompareTo(left.Value));
```

To restrict the query to specific partitions, apply `InPartitions` after building the complete predicate. For example, if the cache service has 257 partitions, the following selects four of them.

```csharp
var scoped = range.InPartitions(257, 0, 63, 64, 256);
var rows = await amounts.QueryAsync(scoped, maxResults: 1000);
long? subtotal = await amounts.AggregateAsync(Aggregations.LongSum(), scoped);
```

The first argument must match the partitioned service's configured count (1–32767). Supply at least one zero-based partition ID. The filter copies the IDs and ignores duplicates. Java requires partition selection at the outermost level. Applying `And`, `Or`, `Not` or another `InPartitions` around it fails locally. Both providers keep the query limit inside the selection. One-shot count and sum use the complete selection.

`QueryAsync(filter, maxResults)` requests at most one extra matching entry with a Java `LimitFilter`. It throws `InvalidOperationException` if more than `maxResults` match, so the caller never mistakes a truncated query for a complete one. `QueryOrderedAsync` checks the same limit before sorting the complete result locally. Comparisons supplied by the application run in .NET. Counts, sums and queries are separate requests and can see intervening changes.

To filter by a Java property, use a single server-side name such as `Extractors.Property<Address, string>("city")`. Call `AddIndexAsync(extractor, ordered: true)` to request an index in natural order. Indexes affect the whole cache. Only the owner should call `RemoveIndexAsync(extractor)`. A lost reply after dispatch raises `UncertainMutationException`. The client never replays index changes.

Use `Extractors.Property<Address, string?>("city").Matches("(?i)boston|cambridge")` for a case-insensitive match on either city. Extend and gRPC send the original pattern to Java. It must match the entire result of Java's `String.valueOf`, so a pattern of `"null"` matches both a null value and the literal string. Use `EqualTo(null)` to select only nulls. Java checks pattern syntax when evaluating the filter.

### Watching a bounded result

Use `Oracle.Coherence.Client.Views` and `Oracle.Coherence.Client.Query` to watch a small filtered result. The first iteration registers the listener before querying. The server evaluates the filter and the optional comparison orders each complete result in .NET.

```csharp
var stock = await session.GetCacheAsync<string, long>("stock");
var low = stock.WatchQueryAsync(
    Extractors.Identity<long>().LessThan(10L), maxResults: 100,
    comparison: (a, b) => a.Value.CompareTo(b.Value),
    eventCapacity: 512, cancellationToken: cancellationToken);

await foreach (var snapshot in low)
{
    Console.WriteLine($"{snapshot.Count} items need replenishment");
}
```

Each enumeration owns its subscription. Every cache change invalidates the last result, even outside the filter. On demand the client coalesces buffered changes, reruns the bounded query and discards results invalidated during the fetch or sort. Consecutive snapshots can be identical. A write may be in flight when a snapshot arrives. A high write rate can delay publication or overflow the buffer. Use this for small, moderately changing data sets.

If more rows match than the bound allows, enumeration fails with `InvalidOperationException`. After an event gap, disconnection, truncate or destroy, discard the previous result. Enumerate again to obtain a fresh registration and complete result. Reacquire a destroyed cache first. The client makes no event replay or transactional snapshot guarantee.

### Keeping a query view current

For a small result that should refresh in the background and recover from listener gaps, open a recovering view explicitly.

```csharp
await using var replenishment = await stock.OpenRecoveringQueryAsync(
    Extractors.Identity<long>().LessThan(10L), maxResults: 100, maxRecoveries: 3,
    comparison: (a, b) => a.Value.CompareTo(b.Value),
    eventCapacity: 512, cancellationToken: cancellationToken);

var current = await replenishment.GetSnapshotAsync(cancellationToken);
Console.WriteLine($"{current.Count} items need replenishment");
```

Opening waits for an acknowledged listener and the first complete result. Every observed change invalidates the result. During a refresh or a gap, `IsReady` is false and `GetSnapshotAsync` waits for a fresh result. Cancelling that wait leaves the view running. Already returned snapshots are historical. Treat keys and values as immutable. Notifications can lag writes, so read directly from the cache when you need a new server read.

A disconnect or truncate requires a new acknowledged listener before querying again. A local buffer overflow can rejoin an existing healthy registration shared by other subscribers. Each rebuild uses a fresh subscription and queries current storage. It never replays missed events or writes. `RecoveryCount` counts attempts against the view's lifetime `maxRecoveries` budget. Normal refreshes do not consume that budget.

A failed registration, query error, result limit violation, destroyed cache or gap beyond the budget faults `Completion` and ends the view. Release and reacquire a destroyed cache before opening another view. Disposing the active view stops its observer, reports listener removal failures and leaves the cache usable. The original `WatchQueryAsync` stream still ends on a gap.

### Processing one entry

Use `InvokeAsync` to read a projection or update an existing counter on its storage member. Both providers use the same Java entry processors.

```csharp
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;

var stock = await session.GetCacheAsync<string, long>("stock");
var decrement = Processors.Increment(-1, returnPrevious: true);
var previous = await stock.InvokeAsync("part-17", decrement);
if (previous.Found)
{
    Console.WriteLine($"Previous stock was {previous.Value}");
}

var addresses = await session.GetCacheAsync<string, Address>("addresses");
var city = Processors.Extract(Extractors.Property<Address, string?>("city"));
var result = await addresses.InvokeAsync("billing", city);
```

The presence check and the processor run in one server invocation. A missing key returns `Found == false` without inserting a mapping. A null projection still has `Found == true`. Use a nullable result type when the property can be null.

`Increment` and `Multiply` operate on signed 64-bit values using Java long arithmetic. They return the updated value unless you request the previous one. If a mutation loses confirmation after dispatch, reconcile the value before retrying. The client raises `UncertainMutationException` and never automatically replays the operation.

### Projecting two properties

Use `Processors.Fragment` to read two named properties from one entry in one invocation. The storage member runs Java's `FragmentExtractor`. The client returns a tuple in the order you requested, even when Java sends the fields in a different order.

```csharp
var location = Processors.Fragment(
    Extractors.Property<Address, string?>("city"),
    Extractors.Property<Address, string?>("state"));
var billing = await addresses.InvokeAsync("billing", location);
if (billing.Found)
{
    var (cityName, stateName) = billing.Value;
    Console.WriteLine($"{cityName}, {stateName}");
}
```

Both `InvokeAsync` and `InvokeAllAsync` support this processor. Missing mappings follow the usual presence rules. A present mapping can produce two null fields. Use distinct, single property names with the exact Java scalar types mapped to `bool`, `byte`, `char`, `short`, `int`, `long`, `float`, `double` or `string`. Use nullable types where needed. Identity, paths, methods, nested fragments and model-valued properties are outside this projection.

The deployment must use POF with the standard Java `FragmentExtractor` and `Fragment` registrations. The fragment result is decoded independently of the application's model registry. Extend requires NamedCache protocol v11 or newer and rejects older proxies locally. With gRPC, support depends on the server's POF types. A server error propagates to the caller. Neither provider fetches the whole value as a fallback.

### Processing a set of keys

Use the same processor with `InvokeAllAsync` to send a single request for an explicit collection of keys.

```csharp
var previousByPart = await stock.InvokeAllAsync(["part-17", "part-21", "part-17"], decrement);
if (previousByPart.TryGetValue("part-17", out long before))
{
    Console.WriteLine($"Previous stock was {before}");
}
```

The client deduplicates keys and preserves the first caller object for each serialized key. Missing keys are omitted from the dictionary. A null result for a present key is included. This bounds the number of results by the number of distinct keys. Choose a batch size that fits your key and result sizes.

Each entry is processed atomically. A failure on one entry can leave changes to other entries in place. If a mutating request fails after dispatch, even with a server error, the client raises `UncertainMutationException` and never replays the request. Reconcile all affected keys before retrying. A failed batch never returns a partial dictionary.

### Scanning a large cache

```csharp
await foreach (var page in amounts.ScanPagesAsync(pageSize: 128, cancellationToken: ct))
{
    foreach (var entry in page)
    {
        Console.WriteLine($"{entry.Key} = {entry.Value}");
    }
}
```

A scan visits all mappings using an opaque server continuation cookie. Public pages contain at most `pageSize` entries. The proxy independently decides how many entries to send per transfer. A transfer above `maxTransferRows` (default 65,536) fails the enumeration. Both bounds count rows, so choose them with value size in mind. The scan is unordered. Concurrent changes can affect which entries are observed. Cancellation, release and connection failure stop the scan. A fresh enumeration starts from the beginning.

## Continuous aggregation

Import `Oracle.Coherence.Client.Processing` to register a count or a 64-bit sum of numeric values on a typed cache. Use the following pattern when the application owns the registration.

```csharp
var amounts = await session.GetCacheAsync<string, long>("amounts");
await using var sum = await amounts.RegisterContinuousAggregationAsync(
    ContinuousAggregations.LongSum());
try
{
    await amounts.PutAsync("first", 10L);
    long? total = await sum.AggregateAsync();
    Console.WriteLine(total);
}
finally
{
    await sum.RemoveAsync();
}
```

Storage members build partial results at registration and update them as entries change. Each `AggregateAsync` fetches a fresh combined result. A one-shot aggregation evaluates the entries for each call. A continuous query view maintains matching entries on the client. `ContinuousAggregations.Count()` returns an integer and `LongSum()` returns a nullable long.

**Ownership matters.** Equal definitions on one cache share one cluster-wide registration, including across sessions. Only the owner should call `RemoveAsync`, which invalidates the registration for everyone. Disposing the handle, releasing the cache or closing the session only stops that caller's access. Remove an owned registration before releasing its cache. A reconnect can query an existing registration but never registers it again automatically. If a registration or removal loses confirmation after dispatch, `UncertainMutationException` indicates an unknown outcome.

Continuous aggregation requires Extend NamedCache version 13 or gRPC CacheService version 2. Both providers check the current connection and raise `NotSupportedException` on older protocols. Ordinary cache access remains available. The service separately checks the capabilities of its storage members. The gRPC proxy can report a service rejection as an operation error even when the protocol supports the request.

## Results and cancellation

- A missing entry has `Found == false`. A stored null has `Found == true` and a null value. Use a nullable value type if null is a valid value. Incompatible values raise `InvalidCastException`.
- Pass a cancellation token as the final argument to bound a cache operation. Cancelling cache acquisition stops the caller's wait. The underlying classic connect, reconnect and cleanup methods run synchronously on background workers. A later acquisition or session disposal may need to wait for a cancelled connection attempt to finish or reach its configured timeout.
- If a dispatched put or remove loses confirmation, `UncertainMutationException` reports that the server may have applied the operation. Reconcile the outcome before retrying. The provider does not replay the write.

The classic synchronous `Tangosol.*` API remains available. This preview supports remote caches and read-through near caches. Standalone local caches, multi-key priming and Topics remain outside this first typed API. The experimental gRPC provider has its own `Coherence.Client.Grpc` package.
