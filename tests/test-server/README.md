#
# Copyright (c) 2000, 2024, Oracle and/or its affiliates.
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

## Readiness across storage and proxy changes

With JDK 21, Maven, Python 3 and the .NET 10 and 11 SDKs on your path, run the following from the repository root.

```sh
python3 tests/scripts/test-extend-readiness.py
```

CI runs this check on Linux, macOS and Windows using the [release resolver](../scripts/coherence-releases.py) output. It tests both the active YY.MM release and mainline against the latest 14.1.1.0.x patch. Local runs resolve the same versions. Maven resolves their runtime classpaths with this fixture's POM. The [client](../ExtendReadiness/Program.cs) starts temporary loopback clusters on dynamic ports, independently of the regular two-member test servers.

For each runtime, the same typed cache handle must report not ready without storage, become ready after a storage member joins, and report unknown destruction state after the proxy stops. Replacing the proxy with the older version must disable readiness while keeping ordinary cache operations available. Finally, a classic client destroys that cache and the typed handle must observe the remote closure.
