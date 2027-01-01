# A shared .NET client for Extend and gRPC

**Implementation plan** | Baseline [4fc55aa](https://github.com/oracle/coherence-dotnet-extend-client/commit/4fc55aab3a87d8834cd73310e4d26e258a1ded8e) | .NET 10 and .NET 11

Keep existing applications running on `Coherence`. Give new code one typed, asynchronous API, with the transport chosen when opening a session. Start on Extend, prove the same application code against gRPC while closing the Extend cache gaps, then add Topics.

The first demonstration should run in **one process**. An unchanged legacy application writes a value. A typed Extend session reads and changes it. A gRPC session reads the change and writes a response that the legacy application can read. Closing either new session leaves the other callers working.

## Agreed design

| Question | Decision |
| --- | --- |
| How do the APIs coexist? | Keep `Tangosol.*` intact. Put the new API under `Oracle.Coherence.Client`. Use one session for multiple key and value types. |
| How do applications choose a transport? | Install an Extend or gRPC provider and select it explicitly on a session builder. Allow both providers in one process. |
| Which programming model? | Use `Task`, `CancellationToken` and `IAsyncDisposable` for the modern API. Keep the existing synchronous API supported. |
| When do assemblies split? | Separate the new contracts and providers immediately. Prove both with the existing POF implementation before extracting reusable serialization. |
| What ships first? | Typed cache access with independently verified capabilities. Introduce Topics after the cache contracts and packaging pass their release checks. |

## 1. Public API and namespaces

| Namespace | Responsibility |
| --- | --- |
| `Tangosol.Net`, `Tangosol.Util.*`, `Tangosol.IO.Pof`, `Tangosol.Web` | Existing types, configuration and synchronous behavior. No renames or new required interface members. |
| `Oracle.Coherence.Client` | `Coherence.CreateBuilder()` entry point, `ICoherenceSession`, `INamedCache<TKey,TValue>`, `CacheValue<T>`, cache capabilities and public errors. |
| `Oracle.Coherence.Client.Extend` and `Oracle.Coherence.Client.Grpc` | `UseExtend` and `UseGrpc` builder methods and provider-specific options. Only application setup imports these. |
| `Oracle.Coherence.Client.Query` and `Oracle.Coherence.Client.Processing` | Typed filters, extractors, ordering, processors, aggregators and continuous aggregation handles. |
| `Oracle.Coherence.Client.Events` and `Oracle.Coherence.Client.Views` | Listener registrations, cache events, near caches and continuous query views. |
| `Oracle.Coherence.Client.Serialization` and `Oracle.Coherence.Pof` | Session format and registration options in the client. Reusable POF readers, writers and model contracts in the extracted codec. |
| `Oracle.Coherence.Client.Topics` | `INamedTopic<T>`, publishers, subscribers, positions, commit results and lifecycle events. |

A session represents a connection context, so the type parameters belong on each named resource. One session can access both `orders<long,Order>` and `customers<Guid,Customer>`. The name `ICoherenceSession` avoids a clash with ASP.NET's `ISession`. C# distinguishes `INamedCache` and `INamedCache<TKey,TValue>` by generic arity. The stateless `Coherence.CreateBuilder()` entry point returns a fresh builder. `ConnectAsync(CancellationToken cancellationToken = default)` opens one independently owned session. Use `Oracle.Coherence.*` for every new public namespace, including POF. A top-level `Coherence` namespace would shadow the bootstrap class in common C# application layouts.

```csharp
using Legacy = Tangosol.Net;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Grpc;

// Existing application startup has already configured its legacy factory.
using Legacy.INamedCache classic = Legacy.CacheFactory.GetCache("orders");
classic[42L] = "placed";

await using ICoherenceSession extend = await Coherence.CreateBuilder()
    .UseExtend("coherence-cache-config.xml")
    .ConnectAsync(ct);

await using ICoherenceSession grpc = await Coherence.CreateBuilder()
    .UseGrpc(grpcEndpoint)
    .ConnectAsync(ct);

await AdvanceOrderAsync(extend, 42L, "placed", "paid", ct);
await AdvanceOrderAsync(grpc, 42L, "paid", "shipped", ct);
if (!Equals(classic[42L], "shipped"))
{
    throw new InvalidOperationException("The classic reader missed the update.");
}

// Single-writer interoperability test. Concurrent writers need a conditional update.
static async Task AdvanceOrderAsync(ICoherenceSession session, long id,
    string expected, string next, CancellationToken ct)
{
    INamedCache<long, string> orders =
        await session.GetCacheAsync<long, string>("orders", ct);
    CacheValue<string> result = await orders.GetAsync(id, ct);
    if (!result.Found || result.Value != expected)
    {
        throw new InvalidOperationException("Unexpected order state.");
    }
    await orders.PutAsync(id, next, ct);
}
```

Here `ct` is the caller's cancellation token and `grpcEndpoint` is a configured URI. Both providers target the same proxy scope and serialization format for the demonstration. A single-provider application installs and imports only its chosen provider. This example illustrates the target API. Phase 1 makes it an executable package-consumer test for Extend and phase 2 adds the gRPC path.

### Shared contract

- **Ownership.** The builder requires one provider and freezes scope, identity, format and type registrations at connection time. A session owns its services, handles and listeners. Repeated acquisition with the same name and types reuses a handle. Reject conflicting type pairs in a session. Releasing a handle allows reacquisition. Disposing a session releases its remaining resources idempotently. Destroying a named resource requires an explicit `DestroyAsync`.
- **Routing.** Resolve an Extend scope through its configured proxy service. Send the gRPC scope in the initialization request. Reject conflicting scope or format settings at startup. Do not emulate scopes by renaming caches or assume that distinct sessions imply separate server data.
- **Data.** `GetAsync` returns `CacheValue<T>` with independent presence and value. Preserve missing, present-null and zero. Reject an incompatible value explicitly. Prove a single-request read on each transport, using a singleton `GetAll` as an Extend candidate. Never pair a get with a later contains check. `PutAsync` overwrites, `TryAddAsync` rejects an existing mapping atomically, and expiry distinguishes default, never and a positive duration.
- **Execution.** Keep configuration and local properties synchronous. Use task-based asynchronous methods with the `Async` suffix and an optional final `CancellationToken` for remote I/O. Use `await using` for session disposal. Thread cancellation and deadlines through the request lifecycle. Complete exactly once on response, cancellation, timeout or disconnect. Ignore late replies. Report uncertain mutation outcomes after dispatch and avoid automatic replay of writes. Use bounded streaming for multi-result APIs. Keep synchronous callers on the existing API.
- **Capabilities.** Expose negotiated support on the resource, for example `cache.Supports(CacheFeature.Readiness)`. Refresh it after reconnect. Unsupported operations fail explicitly with feature and negotiated-version details. A supported readiness call can return false. Keep local handle state, storage readiness and view synchronization distinct.
- **Extensibility.** Keep channel types, message codes, generated protobuf types and the provider interface internal. Give the two signed provider assemblies access to internal contracts through `InternalsVisibleTo` with their public keys. Use optional capability interfaces and extension methods for later functionality. Keep provider-specific types out of application operations.

## 2. NuGet packages and assembly ownership

Keep the repository and solution together. Match new project, assembly and package names. Set each modern project’s root namespace explicitly to `Oracle.` followed by its package ID. Preserve `Tangosol` as the root for both classic projects. Each provider brings in the shared API transitively. Application code that only declares typed contracts can reference `Coherence.Client` directly.

| Package | Direct product dependencies at release | What the consumer gets |
| --- | --- | --- |
| `Coherence` | Existing dependencies unchanged | Original `Coherence.dll` and `Tangosol.*` client. No forced migration, additional provider or gRPC dependency. |
| `Coherence.SessionStore` | `Coherence` | Existing ASP.NET session store, separate from the client session API. |
| `Coherence.Pof` | None | Standalone codec and portable model support, usable without a client connection. |
| `Coherence.Client` | `Coherence.Pof` | Typed API, shared runtime, POF defaults, controls and resource management. No network provider. |
| `Coherence.Client.Extend` | `Coherence.Client`, `Coherence` | Typed Extend access using the existing transport, discovery, TLS and configuration infrastructure. |
| `Coherence.Client.Grpc` | `Coherence.Client` | gRPC provider. Its transport and protobuf dependencies stay here. A gRPC-only consumer needs no classic assembly. |

**Installation.** Keep `Coherence` for existing applications. Add `Coherence.Client.Extend` to migrate one call site at a time. Install `Coherence.Client.Grpc` alone for a new gRPC application. Reference both providers for dual transport. Defer an umbrella package, a DI package and separate feature packages until there is a consumer need.

**Transition.** In the proof, both providers may use a private adapter over the current POF implementation in `Coherence.dll`. Keep that dependency out of the shared public contracts. The gRPC proof stays in development builds until the independent codec passes interoperability checks.

[The built-in POF registry](../../src/Coherence/Config/coherence-pof-config.xml) contains assembly-qualified names. Preserve those names, type IDs, field indexes, serializer behavior and the classic assembly's signing identity. Extract reusable wire logic behind the original public types. Share internal source where necessary to keep existing single-assembly deployments viable. Never define a second copy of a public `Tangosol.*` type. Keep client-specific filter and processor mappings in the client layer.

Put opt-in support for old portable models in `Oracle.Coherence.Client.Extend.Compatibility`, shipped inside the Extend provider. Both providers can use this adapter when installed. A pure gRPC installation uses the new POF contracts. Verify that installing both providers does not register types twice.

**Release policy.** Use one coordinated version for the new packages, with matching versions for internal provider contracts. Preserve the existing packages' release policy and declare the minimum tested classic dependency. Verify proposed package IDs, ownership, signing, symbols, source links and both target frameworks before publication. Validate SDK packing and review the [existing nuspec](../../src/Coherence/Coherence.nuspec) and installer paths separately.

## 3. Phased delivery

Follow the [program tracker](https://github.com/oracle/coherence-dotnet-extend-client/issues/28) for status and dependencies. Each phase has an observable exit condition. The two workstreams in phase 2 can run concurrently after phase 1. A failure of the gRPC proof reopens the API design before it becomes a published contract.

### Phase 0 — Protect existing consumers

GitHub issues [#29](https://github.com/oracle/coherence-dotnet-extend-client/issues/29), [#30](https://github.com/oracle/coherence-dotnet-extend-client/issues/30), [#4](https://github.com/oracle/coherence-dotnet-extend-client/issues/4)

| Work | Acceptance evidence |
| --- | --- |
| Capture the classic API and package baseline | Compare public signatures and assembly identity on .NET 10 and 11. Run an already compiled consumer against candidate binaries and compile a fresh consumer from packed NuGet files. Verify XML, appsettings, embedded resources and custom POF loading. |
| Exercise scoped discovery and session isolation | Cover explicit scope plus proxy name. Keep the cluster NameService unscoped and prefix the explicit proxy name once. Verify the resolved address and independent client shutdown against the two-server fixture. |
| Characterize duplicate keys in [existing issue #4](https://github.com/oracle/coherence-dotnet-extend-client/issues/4) | Record current local, remote, near-cache and CQC behavior, including present-null and racing writers. Preserve legacy overwrite behavior pending a separate compatibility decision. Do not close #4 for a new typed method. |

**Exit.** Legacy consumer tests run from actual packages, a scoped lookup resolves the expected proxy, and the existing compatibility matrix stays green. The decision on changing legacy `Add` can remain open.

### Phase 1 — Deliver a typed session over Extend

GitHub issues [#31](https://github.com/oracle/coherence-dotnet-extend-client/issues/31), [#32](https://github.com/oracle/coherence-dotnet-extend-client/issues/32), [#33](https://github.com/oracle/coherence-dotnet-extend-client/issues/33)

| Work | Acceptance evidence |
| --- | --- |
| Introduce typed contracts and session ownership | Add the shared client and Extend provider. Create a session-owned [configurable factory](../../src/Coherence/Net/DefaultConfigurableCacheFactory.cs). Avoid [global reconfiguration](../../src/Coherence/Net/CacheFactory.cs#L417), which shuts down the previous factory. Test distinct scopes with the same cache name, independent registrations, disposal in either order and continued legacy access. |
| Complete Extend requests asynchronously | Bridge [channel send](../../src/Coherence/Net/Messaging/Impl/Channel.cs#L1181) and [request completion](../../src/Coherence/Net/Messaging/Impl/Request.cs#L298) to tasks. Test response, timeout, cancellation, disconnect and disposal races. Run continuations outside transport locks. No blocking worker per outstanding request. |
| Implement typed cache access | Ensure, read, put, remove, release and reacquire. Validate presence, type mismatch, cancellation, Java interoperation and keys routed by association. Fail unsupported scope configurations explicitly. |

**Exit.** The same application accesses one cache through classic and typed Extend APIs on all six CE lines. Closing the typed session leaves the classic application and its data intact.

### Phase 2A — Close the NamedCache protocol gaps

GitHub issues [#34](https://github.com/oracle/coherence-dotnet-extend-client/issues/34), [#35](https://github.com/oracle/coherence-dotnet-extend-client/issues/35), [#36](https://github.com/oracle/coherence-dotnet-extend-client/issues/36)

| Work | Acceptance evidence |
| --- | --- |
| Readiness and lifecycle | Add NamedCache v11 request 61. Test ready, no storage, recovery and older proxies. Distinguish release, known destruction and unknown disconnect state. |
| Trace propagation | Add NamedCache v12 and CacheService v2. Verify Java trace correlation and per-message POF field positions for cache acquisition, invocation, listeners and events. Compare old-version bytes. |
| Continuous aggregation | Add NamedCache v13 request 62 for registration, query and removal. Check storage member eligibility. Compare maintained results with fresh aggregation after changes, reconnect and removal. |

Implement each wire change once in the existing Extend engine. Expose new operations through the typed provider. Keep the existing `Tangosol.Net.INamedCache` interface unchanged, including for third-party implementers. Raise the advertised version only with the corresponding message support and tests. On a mixed-version reconnect, re-evaluate the negotiated capability before sending another request.

### Phase 2B — Prove gRPC immediately

GitHub issues [#37](https://github.com/oracle/coherence-dotnet-extend-client/issues/37), [#38](https://github.com/oracle/coherence-dotnet-extend-client/issues/38)

| Work | Acceptance evidence |
| --- | --- |
| Open the gRPC proxy channel | Add an isolated gRPC-enabled Java fixture and pin the source of the generated contracts. Open `ProxyService.subChannel`, initialize scope, format and `CacheService` version bounds, then exercise correlation IDs, completion, heartbeat and error handling. |
| Run the same typed cache calls on both transports | Ensure, put, get, remove, release and reacquire with POF. Exchange primitive values, a composite key and an evolvable object both ways. Cover deadline, late response, stream loss, rejected protocol and unsupported operations. |

Start on 27.01-SNAPSHOT and a resolver-selected stable line with the required service. Scope the proof to the bidirectional proxy protocol. Qualify additional lines by actual service negotiation. Keep legacy gRPC v0 outside the first release decision.

**Joint exit for phase 2.** Run the three-client demonstration above against a shared backing cache. The same business method takes either session. Record provider support per operation. Verify that older Extend servers continue working and an unavailable gRPC service never silently selects Extend.

### Phase 3 — Complete and package the shared cache client

GitHub issues [#39](https://github.com/oracle/coherence-dotnet-extend-client/issues/39), [#40](https://github.com/oracle/coherence-dotnet-extend-client/issues/40), [#41](https://github.com/oracle/coherence-dotnet-extend-client/issues/41), [#42](https://github.com/oracle/coherence-dotnet-extend-client/issues/42)

| Work | Acceptance evidence |
| --- | --- |
| Extract POF and prove package independence | Validate Java reference bytes, missing and null values, reference tracking, schema evolution and unknown fields after editing. Check key decoration independently of application bytes. Run classic-only, typed Extend, gRPC-only, both-provider and ASP.NET package consumers. Inspect transitive dependencies. |
| Finish common cache operations | Cover bulk operations, TTL, atomic conditional writes, clear, truncate and explicit destruction. Add typed queries, paging, ordering, indexes, processors and one-shot aggregation. Exercise gRPC readiness and continuous aggregation with their own negotiated operation IDs. |
| Close query and event gaps | Implement local `UniversalExtractor` behavior with CLR and CQC tests. Prioritize regex and partition filters, ordered views and fragment extraction. Test listener acknowledgments, priming, expiry, removal and reconnect. Validate near-cache invalidation and CQC resynchronization after gaps. |
| Qualify the release | Publish a support table for each provider and server capability, runnable migration samples and generated API docs. Verify signed package restore, upgrade and rollback with both target frameworks. |

**Exit.** A standalone gRPC consumer restores without `Coherence.dll`. An Extend-only application brings in no gRPC libraries. A mixed application shares models across providers. Failover tests demonstrate cache and view convergence. Any unsupported operation is documented and tested. No event replay guarantee is implied by a version-update flag.

### Phase 4 — Deliver Topics across transports

GitHub issues [#43](https://github.com/oracle/coherence-dotnet-extend-client/issues/43), [#44](https://github.com/oracle/coherence-dotnet-extend-client/issues/44)

1. Define the shared topic, group, publisher and subscriber contracts. Reuse the session, cancellation and serialization policies. Start with the simplified subscriber, explicit commits and opaque positions paired with channel IDs.
2. Implement Extend `TopicService` and `NamedTopic` negotiation independently of cache negotiation. Implement the gRPC `TopicService` channel behind the same public contracts. Check support for each subscriber mode separately.
3. Verify cross-language publishing and consumption, per-channel ordering, bounded demand, empty reads, full topics, redelivery before commit, restart after commit, uncertain outcomes and lifecycle events. Exercise reassignment and ownership loss. Expose seek and full subscriber controls only where verified.

**Exit.** Java and .NET can publish and consume in both directions over each supported transport. A proxy without Topics still serves caches and reports topic unavailability explicitly.

## 4. Verification and delivery

Keep the [current CI workflow](../workflows/build.yml) and [release resolver](../../tests/scripts/coherence-releases.py) as the baseline. Preserve the three operating systems, two .NET versions and six CE lines, for 36 Extend suite combinations. Keep the two custom servers, TLS, discovery, older proxies, official-image smoke checks and current web-test exclusion. Add gRPC tests separately and expand to the same platform coverage where supported.

| CE line | NamedCache level observed | Extend tests to add |
| --- | ---: | --- |
| 14.1.1.0.x | 10 | Classic and typed cache interoperability, explicit rejection of newer operations |
| 14.1.2.0.x | 11 | Add readiness |
| 15.1.1.0.x | 12 | Add tracing and separately negotiated Topics |
| 26.1.0.0.x, 26.10 including patches, 27.01-SNAPSHOT | 13 | Add continuous aggregation with eligible storage members |

These observations guide test expectations. Discover capabilities at runtime and flag unexpected changes. Record the exact release, negotiated versions and reason for every unsupported case. Reuse Java client test kit POF vectors and recovery scenarios with the other clients. Verify unsupported cases through assertions and report unavailable fixtures as setup failures.

Use small signed-off PRs with tests, migration notes and issue links. Request design review for public APIs, protocol changes and packaging. Check active branch rules and CI on the actual PR head before squash merging. Verify CI on `main` after each merge.

**Outside the current scope.** A full LINQ provider, Entity Framework, named queues, distributed concurrency, vector search, automatic NuGet publishing and changes to existing synchronous semantics each need a separate scope decision. No removal date is proposed for the classic API.
