<!--

  Copyright (c) 2000, 2027, Oracle and/or its affiliates.

  Licensed under the Universal Permissive License v 1.0 as shown at
  https://oss.oracle.com/licenses/upl.

-->

-----
<img src=https://oracle.github.io/coherence/assets/images/logo-red.png><img>

![CI Build](https://github.com/oracle/coherence-dotnet-extend-client/workflows/CI%20Build/badge.svg)
[![License](http://img.shields.io/badge/license-UPL%201.0-blue.svg)](https://oss.oracle.com/licenses/upl/)

# Oracle Coherence for .NET - Community Edition

## Contents
1. [Introduction to Coherence](#intro)
1. [How to Get Coherence Community Edition](#acquire)
1. [Getting Started](#getting-started)
1. [Building](#build)
1. [CLI Hello Coherence Example](#started)
1. [Testing](#testing)
1. [Documentation](#documentation)
1. [Contributing](#contributing)

## <a name="intro"></a>Introduction to Coherence

[Coherence](http://coherence.community/) is a scalable, fault-tolerant, cloud-ready,
distributed platform for building grid-based applications and reliably storing data.
The product is used at scale, for both compute and raw storage, in a vast array of 
industries such as critical financial trading systems, high performance telecommunication
products and eCommerce applications. 

Typically these deployments do not tolerate any downtime and Coherence is chosen due to its 
novel features in death detection, application data evolvability, and the robust,
battle-hardened core of the product that enables it to be seamlessly deployed and 
adapted within any ecosystem.

At a high level, Coherence provides an implementation of the familiar `IDictionary`
interface but rather than storing the associated data in the local process it is partitioned
(or sharded) across a number of designated remote nodes. This partitioning enables
applications to not only distribute (and therefore scale) their storage across multiple
processes, machines, racks, and data centers but also to perform grid-based processing
to truly harness the CPU resources of the machines. 

The Coherence interface `INamedCache` (an extension of `IDictionary`) provides methods
to query, aggregate (map/reduce style) and compute (send functions to storage nodes
for locally executed mutations) the data set. These capabilities, in addition to 
numerous other features, enable Coherence to be used as a framework for writing robust,
distributed applications.

## <a name="acquire"></a>How to Get Coherence Community Edition

For more details on how to obtain and use Coherence, please see the Coherence CE [README](https://github.com/oracle/coherence/tree/main/README.md).

## Getting Started

For the async-first development preview, see [Typed Coherence sessions](assets/nuget-client-readme.md) and the [experimental gRPC provider](src/Coherence.Client.Grpc/README.md).
Check the [server and provider matrix](doc/client-support.md), run the [order migration sample](samples/OrderMigration/README.md), or [download or generate the API reference](tools/client-api/README.md).
For portable models, scalar serialization and binary key decoration without a client dependency, see the [standalone POF preview](src/Coherence.Pof/README.md).
To use instrumented Java `@PortableType` classes, see [Generating compatible C# models](tools/portable-type/README.md).
In a source checkout, reference [Coherence.Client.Extend](src/Coherence.Client.Extend/Coherence.Client.Extend.csproj) to try the new API alongside the classic client. The [implementation plan](.github/plans/dotnet-client-modernization.md) describes the remaining phases.

Coherence for .NET allows .NET applications to access Coherence clustered services, including data, data events, and data processing from outside the Coherence cluster. Typical uses of Coherence for .NET include desktop and web applications that require access to Coherence caches.

Coherence for .NET consists of a lightweight .NET library that connects to a Coherence clustered service instance running within the Coherence cluster using a high performance TCP/IP-based communication layer. This library sends all client requests to the Coherence clustered proxy service which, in turn, responds to client requests by delegating to an actual Coherence clustered service (for example, a Partitioned or Replicated cache service).

See the [documentation](#documentation) for details on building Coherence applications using .NET.

## <a name="build"></a>Building

### Prerequisites and Dependencies

Install the .NET 11 SDK to build the solution. Testing both targets requires the .NET 10 and .NET 11 ASP.NET Core runtimes. The .NET 10 and .NET 11 SDKs include their respective runtimes.

The Coherence for .NET also depends on [docfx](https://dotnet.github.io/docfx/) to build documentation.

The following additional dependencies are required for testing:
1. Java 21 or later for the Coherence CE mainline test server
2. Maven 3.9 or later

The solution builds both `net10.0` and `net11.0`. The client libraries write their assemblies to `src/<project>/bin/<Debug|Release>/<target-framework>`.

To build Coherence clone this repository and run the following commands:

For debug build run:
```
dotnet build
```
For release build run:
```
dotnet build --configuration Release
```
The Release build also writes the client NuGet package to `src/Coherence/bin/Release/`.

To clean all build artifacts from your build system, run the following
command:

```
dotnet clean
```

## <a name="started"></a>CLI Hello Coherence Example
The following example illustrates starting a storage enabled Coherence server, followed by running the HelloCoherence console application. The HelloCoherence application inserts and retrieves data from the Coherence server.

### Build HelloCoherence
1. Using dotnet-cli to create a HelloCoherence console application:
```
dotnet new console --name "HelloCoherence"
```
1. Add a reference to the client project so `dotnet restore` resolves its dependencies. Adjust the path to match your checkout.
```
  <ItemGroup>
    <ProjectReference Include="../coherence-dotnet-extend-client/src/Coherence/Coherence.csproj" />
  </ItemGroup>
```
Also include any Coherence configuration files you may have.

1. Replace Program.cs code with the following source:
```
/*
 * Copyright (c) 2000, 2024, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using Tangosol.Net;
using Tangosol.Net.Cache;
using Tangosol.Run.Xml;
namespace Hello
{
    class Program
    {
        static void Main(string[] args)
        {
            // Display title as the C# console Coherence app and
            // show user the valid commands:
            Console.WriteLine("Coherence for .NET Extend Client");
            Console.WriteLine("The following are the available cache operations:");
            Console.WriteLine("\tcache <cacheName> - specify a cache name to use");
            Console.WriteLine("\tput <key> <value> - put a <key, value> pair into the cache");
            Console.WriteLine("\tget <key> - get the value of a given key from the cache");
            Console.WriteLine("\tremove <key> - remove an entry of the given key from the cache");
            Console.WriteLine("\tlist - list all the entries in the cache");
            Console.WriteLine("\tsize - get the size of the cache");
            Console.WriteLine("\tbye - exit the console");
            Console.WriteLine();
            Console.Write("Map (?): ");

            // Declare variabs.
            String      cacheName  = null;
            INamedCache namedCache = null;
            String      op         = Console.ReadLine().ToLower();
            String[]    opList     = op.Split();

            // Processing cache operations.
            while (opList[0].CompareTo("bye") != 0)
            {
                String key;
                String value;

                if (!opList[0].Equals("cache") && namedCache == null)
                {
                    Console.WriteLine("No named cache.  Please specify a named cache to use.");
                }
                else
                {
                    switch (opList[0])
                    {
                        case "cache":
						    if (opList.Length < 2)
							{
								Console.WriteLine("No cache name.  Please specify a cache name to use.");
							}
							else
							{
								cacheName = opList[1];
								namedCache = CacheFactory.GetCache(cacheName);
							}
                            break;

                        case "put":
						    if (opList.Length < 3)
							{
								Console.WriteLine("No key/value pair.  Please specify the key and value to be put into the cache.");
							}
							else
							{
								key = opList[1];
								value = opList[2];
								namedCache[key] = value;
							}
                            break;

                        case "get":
						    if (opList.Length < 2)
							{
								Console.WriteLine("No key.  Please specify the key to get.");
							}
							else
							{
								key = opList[1];
								var result = namedCache[key];
								Console.WriteLine(result == null ? "NULL" : namedCache[key]);
							}
                            break;

                        case "remove":
						    if (opList.Length < 2)
							{
								Console.WriteLine("No key.  Please specify the key to remove.");
							}
							else
							{
								key = opList[1];
								namedCache.Remove(key);
							}
                            break;

                        case "list":
                            foreach (ICacheEntry entry in namedCache.Entries)
                            {
                                Console.WriteLine(entry.Key + " = " + entry.Value);
                            }
                            break;

                        case "size":
                            Console.WriteLine(namedCache.Count);
                            break;

                        default:
                            Console.WriteLine("Valid operations are: cache, put, get, remove, list, size, and bye.");
                            break;
                    }
                }

                Console.WriteLine("");
                if (namedCache == null)
                {
                    Console.Write("Map (?): ");
                }
                else
                {
                    Console.Write("Map (" + cacheName + "): ");
                }

                // Read cache operation
                op = Console.ReadLine().ToLower();
                opList = op.Split();
            }
        }
    }
}
```

By default, you need to provide a POF configure file, pof-config.xml, in the TargetFramework directory. Below are a sample pof-config.xml file:

```
<?xml version="1.0"?>
<!--
  Copyright (c) 2000, 2020, Oracle and/or its affiliates.

  Licensed under the Universal Permissive License v 1.0 as shown at
  https://oss.oracle.com/licenses/upl.
-->
<pof-config xmlns="http://schemas.tangosol.com/pof">
  <user-type-list>
    <!-- include all "standard" Coherence POF user types -->
    <include>assembly://Coherence/Tangosol.Config/coherence-pof-config.xml</include>

    <!-- include all application POF user types -->
  </user-type-list>
</pof-config>
```

4. Build the HelloCoherence project
```
dotnet build
```

### Start a Coherence server

```
"%JAVA_HOME%\bin\java" -Dcoherence.pof.enabled=true -Dcoherence.log.level=9 -jar coherence.jar
```

### Run the Hello Coherence example

```shell script
dotnet run
```

```
Coherence for .NET Extend Client
The following are the available cache operations:
        cache <cacheName> - specify a cache name to use
        put <key> <value> - put a <key, value> pair into the cache
        get <key> - get the value of a given key from the cache
        remove <key> - remove an entry of the given key from the cache
        list - list all the entries in the cache
        size - get the size of the cache
        bye - exit the console
		
Map (?): cache welcomes

Map (welcomes): get english
NULL

Map (welcomes): put english hello

Map (welcomes): put spanish hola

Map (welcomes): put french bonjour

Map (welcomes): get english
Hello

Map (welcomes): list
french = bonjour
english = hello
spanish = hola

Map (welcomes): bye
```

```
dotnet run
```

```
Coherence for .NET Extend Client
The following are the available cache operations:
        cache <cacheName> - specify a cache name to use
        put <key> <value> - put a <key, value> pair into the cache
        get <key> - get the value of a given key from the cache
        remove <key> - remove an entry of the given key from the cache
        list - list all the entries in the cache
        size - get the size of the cache
        bye - exit the console
		
Map (?): cache welcomes

Map (welcomes): list
french = bonjour
english = hello
spanish = hola

Map (welcomes): bye
```

### <a name="testing"></a>Testing

Build the test server from `tests/test-server` using Java 21.

```
cd tests/test-server
mvn -U clean package
```

The test server defaults to Coherence CE `27.01-SNAPSHOT`. Pass `-Drevision=<version>` to use another release. The [CI workflow](.github/workflows/build.yml) builds the fixture classpath and starts both proxy members with `tests/scripts/start-coherence-fixture.py`.

CI resolves the latest stable patch of each supported Coherence CE line from Maven Central and adds `27.01-SNAPSHOT`. It runs the .NET 10 and .NET 11 integration suites against the two-server fixture on Ubuntu, Windows, and macOS for every selected release. It also checks basic Extend cache operations against each official OCIR image on Linux.

From the repository root, run the suite for both .NET targets. The filter excludes ASP.NET session tests that require the commercial edition of Coherence.

```
dotnet test --filter FullyQualifiedName\!~Tangosol.Web
```

To check compatibility with existing applications, run the following commands at the repository root in a checkout that includes [the baseline commit](https://github.com/oracle/coherence-dotnet-extend-client/commit/4fc55aab3a87d8834cd73310e4d26e258a1ded8e). Use `python` on Windows.

```sh
dotnet build --configuration Release
python3 tests/scripts/test-classic-packages.py
```

The check compares both classic packages with the baseline using .NET SDK package validation. It restores [applications](tests/ClassicConsumer) with just `Coherence` or just `Coherence.SessionStore` as a direct dependency. It runs each baseline executable before the upgrade, after replacing the product assemblies and after restoring the originals. It checks assembly identities, XML configuration, embedded resources, custom POF and ASP.NET service registration using local caches. No server is required.

The [gRPC and Extend fixture](tests/GrpcFixture/README.md#packaged-applications) also restores single-provider and dual-provider applications from a temporary feed. It exercises the packages against the active YY.MM line and mainline on both runtimes.

The [prebuilt package checks](tests/PackageInspector/README.md) exercise the published 14.1.2.2 upgrade and rollback on both runtimes. Upgrade the classic client together with its resolved runtime dependencies. Copying only `Coherence.dll` can leave incompatible versions of Microsoft.Extensions.Configuration in an existing application.

The following commands run the [standalone POF consumer](tests/PofConsumer) from the repository root after a Release build. Use the same Java 21 and Maven setup as the integration fixture. No proxy needs to be running.

```sh
mvn -f tests/test-server/pom.xml -s tests/test-server/.mvn/settings.xml org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath -Dmdep.outputFile=target/fixture-classpath.txt
python3 tests/scripts/test-pof-package.py
```

The check packs `Coherence.Pof` into a temporary feed, restores with an empty package cache and verifies the assembly identity, dependencies, XML docs and symbols. It compares decorated key bytes with Java in both directions on .NET 10 and 11. Java also checks the edits an older .NET model makes to a flat object and a three-level hierarchy. Separate [reference tracking](src/Coherence.Pof/README.md#preserve-shared-objects-and-cycles) cases verify shared instances and cycles in both directions, including through nested object arrays, lists and [maps](src/Coherence.Pof/README.md#read-and-edit-a-map). The map checks cover nullable scalar keys, stored nulls and an unknown map retained by an older reader. Where Java provides its bytecode instrumenter, the check additionally [generates standalone C#](tools/portable-type/README.md#generate-standalone-models) for two generations of a Java hierarchy. CI repeats the package check for every resolved CE line on all three platforms.

## Documentation

For the typed .NET 10 and 11 APIs, download the `client-api-<version>-<commit>` artifact from a
[CI Build](https://github.com/oracle/coherence-dotnet-extend-client/actions/workflows/build.yml) run.
Extract the archive and open `index.html`. The [offline preview guide](tools/client-api/README.md)
explains how to build and check the same bundle locally.

To build the classic API documentation with DocFX, run the following commands.

```
cd doc
docfx docfx.json
```

For further details on developing Coherence for .NET applications, see the documentation [here](https://docs.oracle.com/en/middleware/fusion-middleware/coherence/14.1.2/develop-remote-clients/creating-net-extend-clients.html).

## Contributing

This project welcomes contributions from the community. Before submitting a pull request, please [review our contribution guide](./CONTRIBUTING.md)

## Security

Please consult the [security guide](./SECURITY.md) for our responsible security vulnerability disclosure process.

## License

Copyright (c) 2020, 2025 Oracle and/or its affiliates.

Released under the Universal Permissive License v1.0 as shown at
<https://oss.oracle.com/licenses/upl/>.
