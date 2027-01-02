# Typed gRPC cache interoperability

CI runs this fixture on Linux, macOS and Windows. Run it locally from the repository root with Python 3.8+, Maven 3.9, JDK 21, the .NET 10 and 11 SDKs and access to the Maven and NuGet repositories. Leave loopback ports 18844 (cluster), 18845 (Extend) and 18846 (gRPC) free.

```sh
python3 tests/scripts/test-grpc-cache.py
```

The script uses the exact versions in the [CE release matrix](../scripts/coherence-releases.py). It checks the stable versions against [gRPC proxy metadata](https://repo.maven.apache.org/maven2/com/oracle/coherence/ce/coherence-grpc-proxy/maven-metadata.xml). Missing metadata, a change in artifact availability or a failed server start fails the test.

| CE line | Expected result on each .NET runtime |
| --- | --- |
| 14.1.1.0.x | No matching proxy artifact. Start the exact core release with gRPC enabled. Write via Extend, require gRPC `Unavailable` without fallback, then read and remove the mapping via Extend. |
| 14.1.2.0.x and 15.1.1.0.x | Negotiate CacheService v1 from the client's ordinary v1–2 offer. Verify that a typed continuous aggregation is rejected and the cache remains ready and readable. |
| 26.1.0.0.x, active YY.MM and mainline snapshot | Negotiate v2. Check maintained count and sum against Extend and force a second stream to v1 to verify the version gate. |

For each release with a proxy, the fixture instruments both Java model generations, generates C# from the older one and starts a Java member with both proxies over the same POF data. It runs the migration sample and package consumers on both runtimes, verifies the edits with the newer Java model and starts a separate member for mutual TLS and recovery. The six-line Extend suite runs independently.

## Packaged applications

CI adds `--check-upgrades` to the command above. This mode needs [the pre-#61 preview commit](https://github.com/oracle/coherence-dotnet-extend-client/commit/c16a06a8e6103dd84e0e00d2ff9aff4e8333da19) in the local Git history. It builds the pinned libraries and applications in a separate directory. NuGet checks the candidate API against the pinned packages. For each profile, the fixture runs the original application, replaces only its Coherence assemblies, runs it again, and rolls back to the original libraries for a final run. The standalone gRPC client must return the same parcel bytes throughout, and Java checks the result. All packages stay in temporary local feeds.

The fixture packs the candidate Release outputs once, then builds four copies of the [consumer](../ProviderConsumer) outside the source tree. Each copy has an empty NuGet cache and restores only from the temporary feed. Both target frameworks use the same application code.

| Direct references | Checks |
| --- | --- |
| `Coherence.Client` | The shared API loads without a provider and requires an explicit selection. |
| `Coherence.Client.Extend` | Extend works with its classic dependency and no gRPC packages. |
| `Coherence.Client.Grpc` | The standalone gRPC consumer restores without `Coherence.dll` or the Extend provider. It also rejects XML without the adapter and conflicting registration options. |
| Both providers | Each provider can read a mapped null, update the other provider's entry and remove it after a local release. |

The test checks the restored dependency graph, copied assemblies, public key tokens, XML documentation and symbol packages. The public package applications use the plaintext loopback fixture. The separate interoperability harness also tests mutual TLS. No package is published.

The [gRPC-only application](../ProviderConsumer/StandaloneParcel.cs) uses an older generated model with a composite key. It reads a newer Java parcel, edits it through gRPC and checks the processor and query responses. Java verifies that the unknown fields and hierarchy levels survived. The dual-provider interoperability harness separately exercises the explicit classic XML path.

The [stock update example](../ProviderConsumer/Stock.cs) compiles against the shared API alone. The dual-provider consumer calls it twice, swapping the writer and reader. It checks that an atomic increment, its update event, a bounded query and a one-shot aggregate agree.

## What the test exercises

* Invoke scalar and portable-model extractors, distinguish stored null from absence and race atomic 64-bit updates across providers. Cancel a gRPC increment after classic Extend observes the change and verify there is no replay.

* Process duplicate and missing keys in one request, including null and composite results. Race batches across both providers, check errors on mixed data and cancel a dispatched batch with its reply held.
* Return an immediate HTTP 401 from an in-process handler. Verify that connection startup preserves the gRPC authentication status even if the response arrives before the first write.
* Negotiate the expected `CacheService` version, acknowledge heartbeats and check errors for an unsupported protocol, version or operation and an invalid cache ID. Confirm an unavailable gRPC endpoint fails even when Extend is available.
* Create an ordered index, run bounded filtered queries and one-shot aggregates, and scan the same mappings on both transports. Check stored nulls, overflow and index updates.
* Seed one key per partition from each provider. Query from the other provider and check selected partition IDs, overflow, a stored null, count and sum across 64-bit mask boundaries.
* Put one entry in each of the fixture's 257 partitions and scan in groups of 31, limiting each wire transfer to 200 rows. The gRPC cookie must identify the cache. The Java proxy may omit the cache ID on subsequent map rows for that request.
* Verify continuous count and sum with both providers on v2. Negotiate a separate version 1 stream and check that it rejects continuous aggregation locally while readiness still works.
* Exchange mappings through classic Extend, typed Extend and gRPC. Check absence, stored null, remove, concurrent request correlation, release and independent session disposal.
* Watch an ordered server-filtered query in each direction. Check initial membership, entry, reordering, departure and deletion, then verify that truncation terminates the view and a fresh enumeration rebuilds it.
* Opt in to query view recovery and verify automatic rebuild after truncate, listener isolation and terminal destruction in both directions. Hold the replacement gRPC handshake after a lost write reply and verify that the view withholds stale results until it sees the independent client's update.
* Subscribe to full entry events in each direction. Check stored nulls, old/new values, expiry, isolated overflow, listener release, truncate and destroy. Verify key selection and old/new filter membership through updates and removal, including overflow from excluded events. On a broken mutual TLS stream, require explicit resubscription after reconnect.
* Prime a single key twice in each direction. Check stored null and missing-key observations, sibling isolation, bounded overflow and full old and new values. Verify that a temporary gRPC priming connection also uses mutual TLS.
* Send bulk writes in each direction. Check concurrent bulk replies with missing, repeated, composite and null-valued keys, server expiry and a lost bulk write acknowledgement.
* Race conditional writers across providers, distinguish a stored null from an absent key and cancel a conditional insertion after the server applies it.
* Read and update an instrumented Java `@PortableType` using a composite key. Java verifies the changes and the preservation of unknown fields, an intermediate type and a nested record.
* Delay encrypted responses on a loopback relay during the mutual TLS run. After the classic client observes a write, cancel the wait, exceed the deadline or disconnect. Check that the client reports an uncertain outcome and that a newer write survives. A late reply must not complete a different request.
* Clear, truncate and destroy a dedicated cache from each provider. Observe the other provider, verify handle retirement and reject stale destruction after reacquisition.
* Confirm a server-side destroy event invalidates the old proxy. Reacquisition must allocate a new, ready proxy.
* Close the stream with an unconfirmed mutation pending. Check concurrent reads share one new authenticated stream and an individual cancellation does not disrupt it. Also close the session during negotiation and while a write is outstanding.
* Restart the Java gRPC proxy with its `tls-files` socket provider. An ephemeral CA issues distinct client and server certificates for the test. Check rejection of an untrusted server and a missing client identity, then run cache operations over mutual TLS. The trust policy is local to the test session. The runner removes the temporary keys when the test ends.

## Updating the wire definitions

The [provider's protocol directory](../../src/Coherence.Client.Grpc/Protocol) contains five files from [Coherence CE 26.10](https://github.com/oracle/coherence/tree/23a7d3199a51e074e5507decc8b27b559fc86a4e/prj/coherence-grpc/src/main/proto), including CacheService v2 operation 29.

* `proxy_service_v1.proto`
* `proxy_service_messages_v1.proto`
* `common_messages_v1.proto`
* `cache_service_messages_v1.proto`
* `topic_service_messages_v1.proto` for the [Topics tests](../TopicInterop/README.md)

When updating, copy all five from one revision, update the link above and keep the upstream license headers. The local edits set `option csharp_namespace = "Oracle.Coherence.Client.Grpc.Protocol";`, remove unused imports and strip trailing whitespace. The Topics schema adds `.Topic` to the C# namespace to avoid enum collisions. Keep the wire package, field numbers and service names intact. Building the provider regenerates internal C# bindings under `obj` with Grpc.Tools. Run the script above against the full release matrix before committing an update.
