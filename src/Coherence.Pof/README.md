# Oracle Coherence POF for .NET

This development package targets .NET 10 and 11. Its scalar codec has no client or network dependencies.

```csharp
using Oracle.Coherence.Pof;

byte[] payload = PofScalar.Serialize(42L);
byte[] binary = PofBinary.Wrap(payload, keyDecoration: 123);
ReadOnlySpan<byte> raw = PofBinary.Unwrap(binary, out int? decoration);
long value = (long)PofScalar.Deserialize(raw)!;
```

`PofScalar` handles one raw POF value at a time. It supports null, bool, byte, short, int, long and string. Object writes retain numeric width even for zero. A compact integer from an untyped stream decodes as an int. A POF null is a present value. Missing entries are a cache concern.

Strings default to standard UTF-8. When matching keys written by a Java peer using modified UTF-8, pass `PofStringEncoding.ModifiedUtf8` to `Serialize`. This matters for NUL and supplementary characters. Both forms are readable, but the keys can have different bytes. The Java comparison in CI uses the actual serializer from each resolved CE version.

`PofBinary.Wrap` adds the Coherence external serializer marker to any POF payload. For keys, supply the routing decoration separately when known. `Unwrap` returns a view over the original bytes. On a decorated value it returns only the value component, discarding metadata. Keep the original binary if those decorations must be retained.

Portable models, references, type registration and schema evolution still require the classic codec. Both providers continue using that codec. The standalone envelope can transport their opaque bytes without decoding a model.
