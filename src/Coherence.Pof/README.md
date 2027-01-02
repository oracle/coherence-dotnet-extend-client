# Oracle Coherence POF for .NET

This development package targets .NET 10 and 11. It has no client or network dependencies.

## Read and edit an evolvable object

Register the Java type ID and the schema version your class implements. This example reads a Java `PortableObjectSerializer` value and updates property 0. A newer Java writer might include properties that this class does not know.

```csharp
using Oracle.Coherence.Pof;

var context = PofContext.CreateBuilder()
    .Register<Customer>(7100, version: 1)
    .Build();

var customer = context.Deserialize<Customer>(File.ReadAllBytes("customer.pof"))!;
customer.Name = "Alex";
File.WriteAllBytes("updated.pof", context.Serialize(customer));

public sealed class Customer : IEvolvablePortableObject
{
    public PofEvolution Evolution { get; } = new();
    public string? Name { get; set; }

    public void ReadExternal(IPofReader reader) => Name = reader.ReadString(0);
    public void WriteExternal(IPofWriter writer) => writer.WriteString(0, Name);
}
```

Use one permanent `PofEvolution` per object. Edit the instance you read. The context retains the original bytes of unread properties, including gaps between known indexes. On write it uses the higher of the incoming and implementation versions. `customer.Evolution.GetDataVersion(7100)` returns the incoming version, or null for a fresh instance. Writing to an unread index fails to prevent accidental data loss.

Read and write properties in increasing index order. Missing primitive values read as defaults. Call `HasProperty(index)` before reading when presence matters. `WriteObject` preserves explicit nulls. Java's sparse primitive encoding can omit defaults, including a null string. A simple `IPortableObject` can process unversioned data when it consumes every property.

A built context is immutable and reusable. Separate contexts can register different versions of a model with the same type ID. Only explicitly registered concrete types with public parameterless constructors can be instantiated. Register each referenced object type you intend to read.

## Use Java @PortableType models

For classes written by Java's `PortableTypeSerializer`, generate C# from instrumented Java classes with the repository's `tools/portable-type/GeneratePortableTypes.java --standalone` option. Register the generated root object and its referenced object types.

```csharp
var context = PofContext.CreateBuilder()
    .RegisterPortableType<Parcel>()
    .RegisterPortableType<Destination>()
    .Build();
```

Each annotated class in the inheritance chain has a separate indexed stream. Readers and writers receive the current level's `UserTypeId`. A shared `PofEvolution` retains each level's incoming version, unread fields and entire unknown levels. Register a base class separately if it also appears as a standalone value.

## Read and write object arrays and lists

Use `object?[]` for Java's non-uniform POF array (`T_ARRAY`) and `List<object?>` for a non-uniform collection (`T_COLLECTION`). Each element carries its own type. These containers work at the top level and through `ReadObject` and `WriteObject` on model properties.

```csharp
var context = PofContext.CreateBuilder().WithMaxSequenceLength(4096).Build();
object?[] input = [null, 1L, new List<object?> { "text", new object?[] { null } }];
var copy = context.Deserialize<object?[]>(context.Serialize(input))!;
```

A one-element array containing null is distinct from an empty array, an empty collection and a null value. For typed arrays, uniform collections and other collection implementations, use the classic codec.

## Read and edit a map

Use `PofMap` for Java's non-uniform `T_MAP`. It preserves entry order when reading and writing. Values can contain nested maps, lists, object arrays, scalars and registered models. The map works at the top level and through `ReadObject` and `WriteObject`.

```csharp
var context = PofContext.CreateBuilder().WithMaxSequenceLength(4096).Build();
var map = new PofMap { { null, "default" }, { "note", null }, { 1L, new PofMap() } };
var copy = context.Deserialize<PofMap>(context.Serialize(map))!;
if (copy.TryGetValue("note", out var note) && note is null)
{
    copy["note"] = "updated";
}
```

Keys may be null or any scalar supported by `PofScalar`. Java's boxed numeric types remain distinct, so `1` and `1L` can both be present. Positive and negative floating-point zero are separate keys. NaNs of the same width compare equal. The indexer replaces an existing value in place. `Add` rejects duplicate keys, and the reader rejects duplicate wire keys. Use the classic codec for uniform maps, object keys and other dictionary implementations.

`WithMaxSequenceLength` limits each materialized array or list by element count and each map by entry count. The default is 1,048,576. The limit applies to reads and writes, including nested containers.

## Preserve shared objects and cycles

By default, a repeated object serializes by value. The default reader rejects identity markers and the default writer rejects cycles. For a graph of plain Java `PortableObjectSerializer` models, enable reference tracking explicitly.

```csharp
using Oracle.Coherence.Pof;

var context = PofContext.CreateBuilder()
    .Register<Node>(7300)
    .EnableReferences(maxReferences: 1024)
    .Build();

var node = new Node { Label = "root" };
node.Next = node;
var copy = context.Deserialize<Node>(context.Serialize(node))!;
Console.WriteLine(ReferenceEquals(copy, copy.Next)); // True

public sealed class Node : IPortableObject
{
    public string? Label { get; set; }
    public Node? Next { get; set; }

    public void ReadExternal(IPofReader reader)
    {
        Label = reader.ReadString(0);
        Next = (Node?)reader.ReadObject(1);
    }

    public void WriteExternal(IPofWriter writer)
    {
        writer.WriteString(0, Label);
        writer.WriteObject(1, Next);
    }
}
```

On Java's `SimplePofContext`, use `setReferenceEnabled(true)` to produce these graphs. Each call starts a new identity table. Only registered model instances receive IDs. Two distinct instances that compare equal remain distinct. A reader can resolve references to the current object and its ancestors before their fields are fully populated. Defer logic that requires a complete graph until deserialization finishes.

The reader also accepts ordinary by-value payloads. In a tracked graph every new model has a consecutive identity starting at one, and references must point to an existing identity. The default limit is 65,536 distinct models per tracked value, including the root. Repeated references do not count against this limit. Scalars remain by value.

Use a separate context for evolvable or generated `@PortableType` models. The builder rejects a combination of reference tracking and `IEvolvablePortableObject` at build time. An unread field could contain an identity used elsewhere in the graph. Tracked models must have version zero and read every field. Object arrays, lists and maps share the surrounding model identity table, so a model can point back to itself through a container. Containers serialize by value. Repeated containers decode separately, and cycles that require a container identity are rejected.

## Scalars and cache envelopes

```csharp
using Oracle.Coherence.Pof;

byte[] payload = PofScalar.Serialize(42L);
byte[] binary = PofBinary.Wrap(payload, keyDecoration: 123);
ReadOnlySpan<byte> raw = PofBinary.Unwrap(binary, out int? decoration);
long value = (long)PofScalar.Deserialize(raw)!;
```

`PofScalar` and `PofContext` process one raw POF value at a time. Both support null, bool, byte, char, short, int, long, float, double and string. Object writes retain numeric width even for zero. Untyped compact integer tags decode as int and compact infinity and NaN tags decode as double. A POF null is a present value. Missing entries are a cache concern.

Strings default to standard UTF-8. When matching keys written by a Java peer using modified UTF-8, pass `PofStringEncoding.ModifiedUtf8` to `PofScalar.Serialize` or the builder's `WithStringEncoding`. This matters for NUL and supplementary characters. Both forms are readable, but the keys can have different bytes.

`PofBinary.Wrap` adds the Coherence external serializer marker to any POF payload. For keys, supply the routing decoration separately when known. `Unwrap` returns a view over the original bytes. On a decorated value it returns only the value component, discarding metadata. Keep the original binary if those decorations must be retained.

## Current limits

Model properties can be scalars, object arrays, lists, maps or registered objects. An evolvable model can preserve unread wire data such as uniform arrays, uniform maps, maps with unknown model keys and dates without materializing them. The codec limits nesting to 64 levels and rejects unknown wire tags. The gRPC provider uses this codec by default. Pass a built context through `GrpcOptions.PofContext`. For classic Extend or explicitly configured gRPC XML models, use the generator’s default classic mode.
