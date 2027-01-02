#
# Copyright (c) 2000, 2027, Oracle and/or its affiliates.
#
# Licensed under the Universal Permissive License v 1.0 as shown at
# http://oss.oracle.com/licenses/upl.
#

The `keystore.jks` was created from `tests\Coherence.Tests\Net\Ssl\server.cer` with the following command:

```shell script
%JAVA_HOME%\bin\keytool -importcert -alias server -file tests\Coherence.Tests\Net\Ssl\server.cer -keypass password -keystore tests\Coherence.Tests\Config\keystore.jks -storepass password
```

Note: when it asks if you trust this cert, say yes.

The `trust.jks` was created from `tests\Coherence.Tests\Net\Ssl\CA.cer` with the following command:

```shell script
%JAVA_HOME%\bin\keytool -importcert -trustcacerts -alias serverCA -file tests\Coherence.Tests\Net\Ssl\CA.cer -keypass password -keystore tests\Coherence.Tests\Config\trust.jks -storepass password
```

Note: when it asks if you trust this cert, say yes.

## Extend tracing

With JDK 21, Maven, Python 3 and both .NET SDKs, run the following command at the repository root.

```sh
python3 tests/scripts/test-extend-tracing.py
```

The isolated `Tracing` Maven profile supplies the OpenTelemetry SDK and a local logging exporter to enable Java tracing without a collector. The test sends traced and untraced POF frames for each CacheService v2 and NamedCache v12 message through [the CE message factories](../scripts/TraceInterop.java) on the active YY.MM line and mainline. Java verifies both IDs and serializes the messages back to .NET, which checks the IDs, trace flags and state. This test needs no running cluster.

The regular compatibility matrix separately checks cache acquisition and reads with a live proxy before and after reconnect. It observes request bytes on a loopback connection and uses the negotiated protocol versions to determine whether each trace belongs on the wire.

## Readiness across storage and proxy changes

With JDK 21, Maven, Python 3 and the .NET 10 and 11 SDKs on your path, run the following from the repository root.

```sh
python3 tests/scripts/test-extend-readiness.py
```

CI runs this check on Linux, macOS and Windows using the [release resolver](../scripts/coherence-releases.py) output. It tests both the active YY.MM release and mainline against the latest 14.1.1.0.x patch. Local runs resolve the same versions. Maven resolves their runtime classpaths with this fixture's POM. The [client](../ExtendReadiness/Program.cs) starts temporary loopback clusters on dynamic ports, independently of the regular two-member test servers.

For each runtime, the same typed cache handle must report not ready without storage, become ready after a storage member joins, and report unknown destruction state after the proxy stops. Replacing the proxy with the older version must disable readiness while keeping ordinary cache operations available. Finally, a classic client destroys that cache and the typed handle must observe the remote closure.

The same fixture also verifies both continuous aggregation capability checks. A current proxy with [a storage member that withdraws its capability](../ExtendReadiness/LegacyStorage.java) rejects registration. A fully capable cluster accepts a count, and after reconnect to a legacy proxy the same handle must reject queries locally. This simulates the missing service advertisement on a modern Java member. The proxy downgrade uses an actual older release.

## Fragment projection vectors

[FragmentExtractorTests](../Coherence.Tests/Util/Extractor/FragmentExtractorTests.cs) compares the outgoing POF bytes with a Java projection and reads a nested result with null and positional attributes. To reproduce both hex strings using [FragmentVectors.java](../scripts/FragmentVectors.java), run the following from the repository root with JDK 21 and Maven. No cluster is needed.

```sh
cd tests/test-server
mvn -q -s .mvn/settings.xml -Drevision=26.10 package org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath -Dmdep.outputFile=target/fixture-classpath.txt
java -cp "target/classes:$(cat target/fixture-classpath.txt)" ../scripts/FragmentVectors.java
```

Append `typed` to the Java command to reproduce the guarded processor and single result in [FragmentFrames](../GrpcInterop/FragmentFrames.cs). The gRPC interoperability suite checks those frames, including malformed, incomplete and incorrectly typed replies, on .NET 10 and 11. To repeat the checks offline after the interoperability build, run `dotnet tests/GrpcInterop/bin/Release/net10.0/GrpcInterop.dll fragment-frames` from the repository root. Substitute `net11.0` to check the other runtime.

The regular CI suites also invoke the projection against Java on each supported line. On CE 14.1.1.0.x they verify a local rejection and continued use of the same channel because that line lacks the fragment POF types.
