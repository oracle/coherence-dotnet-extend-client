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

Model properties can be scalars or registered objects. An evolvable model can also preserve unread wire data such as arrays, maps and dates without materializing them. The codec limits nesting to 64 levels and rejects identity and reference markers, cycles and unknown wire tags. Shared instances serialize by value. Both network providers still use the classic codec and its existing model contracts. Use the generator's default mode for those providers.
