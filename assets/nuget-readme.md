**Oracle Coherence CE** (Community Edition) is a free and open source edition of [Oracle Coherence](https://www.oracle.com/middleware/technologies/coherence.html), first and market-leading in-memory data grid. 

Since its initial release in 2001, it has been used by thousands of customers across many industries to power some of the mission critical systems you use every day. Often imitated, but never duplicated, it is now available for everyone to use free of charge.

### About Oracle Coherence Extend Client for .NET

**Oracle Coherence Extend Client for .NET** allows .NET applications to access Coherence clustered services, including data, data events, and data processing from outside the Coherence cluster. Typical uses of Coherence for .NET include desktop and web applications that require access to Coherence-managed data.

Coherence Extend Client for .NET is a lightweight .NET library that connects to a Coherence\*Extend clustered service instance running within the Coherence cluster using a high performance TCP/IP-based communication layer. This library sends all client requests to the Coherence\*Extend clustered service which, in turn, responds to client requests by delegating to an actual Coherence clustered service (for example, a *Partitioned* or *Replicated* cache service).

An `INamedCache` instance is retrieved via the `CacheFactory.GetCache()` API call. Once it is obtained, a client accesses the `INamedCache` in the same way as it would if it were part of the Coherence cluster. The fact that cache operations are being sent and executed on a remote cluster node (over TCP/IP) is completely transparent to the client application.

For more information, see [Oracle Coherence Client for .NET Documentation](https://docs.oracle.com/en/middleware/fusion-middleware/coherence/14.1.2/net-reference)

### Using the same extractor locally and on a server

A `Tangosol.Util.Extractor.UniversalExtractor` can read a CLR object directly or filter a `ContinuousQueryCache` that stores values locally. For example, if the CLR class exposes a public `City` property and its Java counterpart exposes `getCity()`, both can use the same filter.

```csharp
var city = new UniversalExtractor("city");
var inBoston = new EqualsFilter(city, "Boston");
var localKeys = view.GetKeys(inBoston);
var serverKeys = cache.GetKeys(inBoston);
```

Local extraction checks public instance properties, fields and accessors. It accepts JavaBean names such as `getCity()` and falls back to the canonical key on an `IDictionary`. Null targets and missing dictionary keys return null. Missing or ambiguous CLR members raise `ArgumentException`. For a parameterized method use the `()` suffix, for example `new UniversalExtractor("substring()", new object[] { 1 })`. The extractor sends the original spelling and arguments to Java. Choose a member with compatible behavior on both models.

### Matching a regular expression

A classic Extend query and a local continuous view can use the same `RegexFilter` from `Tangosol.Util.Filter`.

```csharp
var cities = new RegexFilter(new UniversalExtractor("city"), "Boston|Cambridge");
var localKeys = view.GetKeys(cities);
var serverKeys = cache.GetKeys(cities);
```

The pattern must match the entire extracted text, so this example excludes “East Boston”. Both engines convert a null value to the text `null`. Local evaluation uses the .NET regular expression engine with invariant culture and a one-second timeout per value. Java receives the original pattern. For consistent results, use string properties and syntax supported by both engines. Character classes, case folding, line breaks and the string representation of other types can differ.

### Restricting a query to particular partitions

Use the target service’s configured partition count to construct a `Tangosol.Net.Partition.PartitionSet`. Mark the zero-based partition IDs to query. Wrap the predicate in a `PartitionedFilter` as the outermost filter.

```csharp
var partitions = new PartitionSet(partitionCount);
partitions.Add(0);
partitions.Add(1);
var keys = cache.GetKeys(new PartitionedFilter(cities, partitions));
```

Partition selection requires a remote partitioned cache. Local evaluation throws `NotSupportedException` because a value alone cannot determine its partition. These filters are available on classic Extend. The typed client and gRPC adapter do not yet expose them.

### Projecting a fragment

Use `Tangosol.Util.Extractor.FragmentExtractor` to return only selected values. For example, a customer has an address with a city and a state. This classic Extend query runs on Java and returns a `Tangosol.Util.Fragment`. The same projection can run directly on a CLR customer with `projection.Extract(customer)`.

```csharp
var projection = new FragmentExtractor(
    new UniversalExtractor("name"),
    new ChainedFragmentExtractor(new UniversalExtractor("address"),
        new UniversalExtractor("getCity()"),
        new UniversalExtractor("state")));
var result = (Fragment) cache.Invoke(customerId, new ExtractorProcessor(projection));
var address = result.GetFragment("address");
var city = (string) address.Get("city");
bool included = address.TryGetValue("state", out var state);
```

The nested fragment is keyed by its source property. JavaBean accessors such as `getCity()` use the canonical key `city`. Only unnamed extractors, including methods with arguments, consume positional keys such as `$0` and `$1`. A projected null still returns `true` from `TryGetValue`. Use `ToDictionary()` to copy the values and convert nested fragments recursively.

Classic Extend requires NamedCache protocol v11 or later for remote fragment projections. This conservative check covers the tested CE lines. The 14.1.1.0.x line negotiates v10 and lacks the fragment POF types. The client throws `NotSupportedException` locally and keeps the channel open. A newer protocol permits the request but all participating servers still need the fragment types. Local projections work independently of the server. The typed client and gRPC adapter do not yet expose fragment queries.

### Additional Information

* [Oracle Coherence CE Web Site](https://coherence.community/)
* [Oracle Coherence CE Blog](https://medium.com/oracle-coherence)
* [Oracle Coherence YouTube Channel](https://www.youtube.com/user/OracleCoherence)
* [Oracle Coherence CE Source Code](https://github.com/oracle/coherence)
* [Oracle Coherence Extend Client for .NET Source Code](https://github.com/oracle/coherence-dotnet-extend-client/tree/main)
