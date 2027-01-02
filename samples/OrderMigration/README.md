# Migrate one order from classic Extend

This [console application](Program.cs) moves a single order through three states in one process. The classic client places it. Typed Extend marks it paid. Typed gRPC marks it shipped. Both providers call the same `AdvanceAsync(ICoherenceSession, …)` method.

The sample closes gRPC and reads the final state through the still-open Extend session. It then closes Extend and checks the original classic handle. It removes only its own generated key.

## Try it with the repository fixture

From the repository root, use the [interoperability harness](../../tests/GrpcFixture/README.md). It requires the .NET 10 and 11 SDKs, Python 3.8 or later, JDK 21, Maven 3.9 and access to the Java and .NET dependencies. Leave loopback ports 18844–18846 free.

```sh
python3 tests/scripts/test-grpc-cache.py
```

On Windows use `python` for the same script. The harness starts a test cluster, runs the sample and the other interoperability checks, and stops the cluster. Look for a line like the following for each runtime and server combination.

```text
Order 74623d23cc7e4bf8bd9030e5da37ceb2 placed in classic, paid via Extend and shipped via gRPC.
```

## Run just the sample

With both proxies already running on a test cluster, supply the path to your Extend cache XML and the gRPC proxy URI. Both must address the same POF-backed `orders` cache in the default scope. The [example XML](../../tests/GrpcInterop/extend.xml) and plaintext URI below target a local development cluster. These commands build from this checkout and need no published client packages.

```sh
dotnet run --project samples/OrderMigration -f net10.0 -- tests/GrpcInterop/extend.xml http://127.0.0.1:18846
dotnet run --project samples/OrderMigration -f net11.0 -- tests/GrpcInterop/extend.xml http://127.0.0.1:18846
```

## Move the method into an application

1. Keep the application's existing classic factory configuration and shutdown code. The standalone sample initializes and closes its own factory.
2. Add the typed Extend provider and call `AdvanceAsync` with the Extend session. `TryUpdateAsync` checks the expected state and writes the next state atomically. A false result means the key is missing or another state was observed.
3. Add the gRPC provider when its endpoint is ready. Change only the session passed to `AdvanceAsync`. The sample uses string keys and values supported by both default serializers. For custom models, see [provider and POF requirements](../../doc/client-support.md).
4. If `UncertainMutationException` is raised, reconcile the stored order state before considering another transition. The sample lets the error propagate. The timeout bounds asynchronous calls and leaves classic synchronous calls subject to their own configured timeouts.
