# Typed .NET client compatibility

This is a development preview for .NET 10 and .NET 11. The table describes the repository’s test targets and runtime checks. It does not establish a release date or production support commitment.

## Choose a provider

| Application | Direct reference | Connection |
| --- | --- | --- |
| Keep the synchronous API | `Coherence` | Existing `Tangosol.Net.CacheFactory` setup |
| Add typed access alongside classic code | `Coherence.Client.Extend` | `Coherence.CreateBuilder().UseExtend(xmlPath)` |
| Use a standalone gRPC client | `Coherence.Client.Grpc` | `Coherence.CreateBuilder().UseGrpc(endpoint)` |
| Share application methods across transports | Both providers | One builder and one `ConnectAsync` call per session |

The typed API has no implicit provider or automatic transport fallback. The [migration sample](../samples/OrderMigration/README.md) uses the same conditional update with both providers, then checks that the original classic handle remains usable. See the [typed API guide](../assets/nuget-client-readme.md) and [generate the API reference](../tools/client-api/README.md) for the exact signatures in your checkout.

## Coherence CE lines

The [release resolver](../tests/scripts/coherence-releases.py) selects the latest patch on each stable line from Maven Central and includes the explicit development snapshot. Run `python3 tests/scripts/coherence-releases.py` for the exact versions and public image references. A patch can change the observed levels. The client uses the protocols negotiated with the connected proxy.

| CE line | Extend CacheService / NamedCache | Extend readiness | Extend W3C trace fields | Extend continuous count and sum | gRPC CacheService in CI |
| --- | --- | --- | --- | --- | --- |
| 14.1.1.0.x | 1 / 10 | Unavailable | Omitted | Unavailable | No published proxy |
| 15.1.1.0.x | 2 / 12 | Available | Available | Unavailable | v1 |
| 14.1.2.0.x | 1 / 11 | Available | Omitted | Unavailable | v1 |
| 26.1.0.0.x | 2 / 13 | Available | Available | Eligible | v2 plus a v1 probe |
| 26.10 and patches | 2 / 13 | Available | Available | Eligible | v2 plus a v1 probe |
| 27.01-SNAPSHOT | 2 / 13 | Available | Available | Eligible | v2 plus a v1 probe |

- **Extend** runs the two-server integration suite against all six lines. Even the oldest line exercises real cache operations. The table shows protocol levels for these Java fixtures. The [readiness](../tests/Coherence.Tests/Client/CacheReadinessTests.cs) and [continuous aggregation](../tests/Coherence.Tests/Client/ContinuousAggregationTests.cs) tests log the actual NamedCache version and assert rejection below each minimum.
- **gRPC** uses the bidirectional `ProxyService.subChannel`. The [interoperability fixture](../tests/GrpcFixture/README.md) offers CacheService v1–2. It checks readiness and rejection of continuous aggregation on v1, plus continuous count and sum on v2. It also pins a separate v1 stream on v2 servers. For 14.1.1, CI verifies that Maven Central has no matching `coherence-grpc-proxy`, checks that a gRPC connection fails without fallback and exercises Extend on the same member. The legacy gRPC v0 API is outside this profile.
- **Readiness** uses Extend NamedCache v11 request 61 or gRPC CacheService v1 operation 9. A supported call may return false when storage is unavailable. An older Extend proxy raises `NotSupportedException`. A transport failure remains an error.
- **Tracing** carries W3C activity context on Extend CacheService v2 and NamedCache v12 messages. Older contracts omit it. The [Java trace correlation check](../tests/scripts/test-extend-tracing.py) runs on the active stable line and the snapshot. This preview has no equivalent gRPC trace carrier.
- **Continuous aggregation** requires Extend NamedCache v13 request 62 or gRPC CacheService v2 operation 29. Eligible storage members are also required. Identical definitions share a cluster-wide registration. Disposing a handle is local. Only the owner should use `RemoveAsync`. A reconnect can query a surviving registration and never silently recreates it.

## Operation boundaries

| Capability | Typed Extend | Typed gRPC | Application considerations |
| --- | --- | --- | --- |
| Address and transport | Remote cache XML with direct addresses or NameService discovery, including scoped lookup | Explicit HTTP/2 endpoint and optional scope | For Extend scope, use NameService with an unqualified proxy service name. The gRPC provider has no discovery or application authentication in this preview. HTTPS supports TLS configuration and client certificates. |
| POF | Classic POF registry with independent session registrations, including associated keys | Standalone scalar context or explicit `GrpcOptions.PofContext` | A gRPC-only restore excludes the classic assembly. To read classic models via XML, install the Extend provider and set `GrpcOptions.PofConfiguration` instead of `PofContext`. Standalone [POF maps](../src/Coherence.Pof/README.md) support scalar keys including null. Uniform maps and model keys can pass through as unread data. Key association is outside the gRPC proof. See [Java model generation](../tools/portable-type/README.md). |
| Presence, expiry and writes | Singleton GetAll, server expiry, batch operations and conditional Invoke | Optional value, server TTL, batch operations and conditional Invoke | Use `Found` to distinguish a missing mapping from stored null. Use conditional operations for atomic changes to a single mapping. |
| Entry processing | Invoke and InvokeAll | Invoke with one key or a key collection | Extract, increment and multiply operate on existing entries. Explicit batches are atomic per entry and omit missing keys. A failure can leave some updates applied. |
| Fragment projection | NamedCache v11 or newer in this matrix | Single or batch invocation | `Processors.Fragment` projects two distinct named scalar properties. The oldest Extend profile rejects the request before dispatch. |
| Queries and aggregates | NamedCache requests | CacheService requests | `Matches` uses Java whole-string matching. Apply `InPartitions` last and supply the service partition count. A bounded query fails on overflow. Ordering sorts the complete bounded result locally. Scans use unordered server cookies and stop on disconnect. Count and long sum also work without a maintained registration. |
| Entry events | Full filter listener | MapListener | Subscribers share a remote registration on the handle. Buffers are bounded. Key selection and transition predicates run locally. `SubscribeAsync` delivers changes after registration. Use `SubscribePrimedKeyAsync` for an initial key observation. Changes can overlap priming. |
| Near cache and ordered query view | Listener invalidation and bounded reads | Listener invalidation and bounded reads | Near-cache hits can lag notifications. `WatchQueryAsync` coalesces changes and refreshes the bounded result. Concurrent writes can affect a snapshot. Reopen a near cache after a gap. For views, start a new enumeration or opt into `OpenRecoveringQueryAsync` with a bounded recovery budget. |
| Cache lifetime | Truncate from NamedCache v6, destroy by name, inferred peer destruction | Truncate and destroy by cache ID, explicit destruction event | Release affects the shared local handle. Destroy affects all users. Prevent concurrent destruction and recreation by other clients. `IsDestroyed` can be unknown after disconnection. |

After connection loss, a subsequent cache operation can acquire a new binding. A dispatched write that loses confirmation raises `UncertainMutationException`. Inspect the affected state before retrying. Listener overflow, disconnect, truncate and destroy invalidate the stream. Recovering views discard invalid snapshots and query current state after subscribing again. Rebuild other dependent state explicitly. Neither path replays missed events.

A full LINQ provider remains outside the typed preview.

## Topics preview

The [Java interoperability fixture](../tests/TopicInterop/README.md) exercises a separate topic service through `GetTopicAsync<T>`. It targets paged topics on 15.1.1, 26.1.0, 26.10 and 27.01-SNAPSHOT over both providers. The 14.1.1 Extend and 14.1.2 Extend and gRPC controls require explicit rejection of Topics with continued cache access. The cache protocol version alone does not establish topic support.

Both transports support channel and group queries, durable group creation and deletion, explicit publication channels, bounded receives, manual commits and topic destruction. Simple subscribers on paged POF topics support named groups, anonymous readers, channel selection, allocation queries and per-delivery commit checks. Select `TopicSubscriberMode.Full` for direct channel reads, acknowledged heartbeats, heads, tails, last committed positions, peek and seek by position or publication time. `CanSeekAsync` and `CanSeekByTimestampAsync` require a live full reader with current channel ownership. Timestamp seek resumes strictly after the specified instant up to the observed tail. Later appends remain eligible. The default simple reader cannot seek. A seek can roll back group progress and invalidates earlier receipts on that channel. If the server's committed position remains ahead of the acknowledged seek, the reader raises an uncertain outcome and requires a fresh subscriber.

`IsActive` reflects the observed local binding. After it becomes inactive, reacquire the topic from the session and create a fresh subscriber to resume from durable progress. Named groups can opt into bounded recovery on receive through `session.OpenRecoveringSubscriberAsync<T>`. Only a confirmed connection failure triggers a rejoin. Uncommitted messages can be redelivered. A full topic declines an offer with `TopicPublishStatus.Full`. A dispatched mutation with a lost confirmation raises `UncertainTopicOperationException`. Reconcile the outcome before retrying. Coordinate destruction and recreation because both providers target the server topic by name.

## Qualification evidence

The [CI workflow](../.github/workflows/build.yml) targets Linux, macOS and Windows on both .NET runtimes. The six-line Extend suite retains its `Tangosol.Web` exclusion. The separate Linux [official-image smoke test](../tests/Coherence.ExtendSmoke/Program.cs) checks classic and typed Extend from packages. The gRPC job runs the migration sample over plaintext loopback and tests mutual TLS separately.

The [classic package checks](../tests/scripts/test-classic-packages.py) test fresh installation, replacement of binaries under an already compiled application and rollback for classic and ASP.NET consumers. The [preview package checks](../tests/scripts/provider_packages.py) restore the API alone, each provider and both together from a local feed. They check API compatibility, assembly identity, dependency isolation, documentation and symbols. CI also runs the [pre-#61 preview applications](../tests/GrpcFixture/README.md#packaged-applications) before and after replacing the client libraries, then restores the original libraries and reruns the same binaries. The baseline is a source revision. These checks do not certify release signatures or upgrades from a published typed package.
