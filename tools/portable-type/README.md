# Generate C# models from Java @PortableType classes

Use the **instrumented** model JAR or class directory that the Java application uses. The generator reads the runtime `@PortableType`, `@Instrumented` and `@PofIndex` metadata. It takes each property's index from the compiled class, since Java's field order and annotation order can differ from the wire order.

## Run the generator

Use JDK 21, the Coherence JAR, your model JAR and their dependencies. From the repository root on macOS or Linux, run

```sh
java -cp "lib/*:models.jar" tools/portable-type/GeneratePortableTypes.java \
    Parcel.g.cs Example.Models com.example.Parcel
```

On Windows use `;` between classpath entries. The first argument is the output file, the second is the C# namespace and the rest are fully qualified Java model class names. The generator follows the annotated base classes and references to other portable models. Pass multiple roots in one invocation to share their common classes. Put the generated file in a project referencing `Coherence.Client.Extend`. Keep application logic in separate partial class files.

```csharp
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Example.Models;

await using var session = await Coherence.CreateBuilder()
    .UseExtend("coherence-cache-config.xml",
        options => options.RegisterPortableType<Parcel>())
    .ConnectAsync();

var parcels = await session.GetCacheAsync<long, Parcel>("parcels");
```

Register each referenced object hierarchy as well. If you already have an XML registry, use the same type IDs and `Tangosol.IO.Pof.PortableTypeSerializer, Coherence` for each level. Avoid registering the same class both programmatically and in XML.

## Generate standalone models

For offline serialization with [Coherence.Pof](../../src/Coherence.Pof/README.md), put `--standalone` before the output file. The generator uses the same instrumented Java field indexes in both modes.

```sh
java -cp "lib/*:models.jar" tools/portable-type/GeneratePortableTypes.java \
    --standalone Parcel.g.cs Example.Models com.example.Parcel
```

```csharp
using Oracle.Coherence.Pof;
using Example.Models;

var context = PofContext.CreateBuilder()
    .RegisterPortableType<Parcel>()
    .RegisterPortableType<Destination>()
    .Build();
var parcel = context.Deserialize<Parcel>(File.ReadAllBytes("parcel.pof"))!;
parcel.Weight = 29;
File.WriteAllBytes("updated.pof", context.Serialize(parcel));
```

Register the referenced `Destination` when the parcel contains one. Each constructed context owns its registrations. Generated types use `Oracle.Coherence.Pof.IEvolvablePortableObject` and share one `PofEvolution` per instance across all levels. Standalone generation supports Java primitives, strings and other supported portable classes. It rejects arrays. Use the default generator for the existing network providers.

Run `python3 tests/scripts/test-pof-package.py` after the Release build and [Maven classpath setup](../../README.md#testing) to exercise this mode without a running server. Every CE line exercises a hand-written Java hierarchy. Lines providing `PortableTypeGenerator` also instrument the two generations of Java classes and verify the edits from the standalone .NET 10 and 11 consumers in Java.

## How versioning works

In default mode each generated class implements the methods used by the existing .NET `PortableTypeSerializer`. The serializer writes one nested POF stream per type, in increasing type ID order. Property indexes are local to the declaring class. Every level has its own implementation version, incoming data version and unread remainder. A shared `EvolvableHolder` retains whole levels unknown to an older reader. Update the object you read to preserve those bytes across a read-modify-write.

Keep the Java hierarchy and IDs authoritative. Add fields in a new version with the correct `since` value and regenerate. Avoid changing an existing index or wire type. This tool generates the data contract only. Java constructors, custom default values, field transformations and application methods require separate review.

## Scope and verification

The default generator supports standard instrumented `@PortableType` classes and Java records with `@Portable` fields for Java primitives, primitive arrays, strings and other supported portable classes. Java bytes map to C# `byte` to preserve their bits. Generated properties use capitalized backing field names. Java records generate mutable partial classes so each instance can keep its unread POF data. The generator rejects uninstrumented input, nonstandard serializers, unsupported field mappings, missing indexes and duplicate type IDs or class names. Collections, maps, dates, enums, boxed scalar types, custom serializers and cyclic object graphs need separate handling. Use a manual serializer or model for these.

With the [two-member fixture](../../tests/test-server/README.md) running on CE 27.01-SNAPSHOT and its Maven classpath in `tests/test-server/target/fixture-classpath.txt`, run

```sh
bash tests/scripts/test-portable-types.sh
```

The [test](../../tests/PortableTypes/Program.cs) compiles and instruments two generations of a Java hierarchy. The older model has two classes. The newer one adds a middle class and evolves the base and leaf independently. The leaf includes a reference to a Java record unknown to the old model. Java writes a parcel, then two .NET sessions use different generated models for the same cache. Java reads the .NET result and verifies the updates and retained fields. Both .NET 10 and 11 run this exercise in the Linux mainline job.
