/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

var assembly = typeof(PofScalar).Assembly;
var identity = assembly.GetName();
if (identity.Name != "Coherence.Pof" || Convert.ToHexString(identity.GetPublicKeyToken()!) != "0ADA89708FDF1F9A"
    || assembly.GetReferencedAssemblies().Any(a => !a.Name!.StartsWith("System.", StringComparison.Ordinal))
    || assembly.GetExportedTypes().Any(t => t.Namespace != "Oracle.Coherence.Pof"))
{
    throw new InvalidOperationException($"Unexpected standalone POF assembly or dependencies in {identity}.");
}

object?[] values = [null, true, false, (byte)127, (short)-1, 1, 0L, -12345, int.MinValue,
    int.MaxValue, long.MinValue, long.MaxValue, "", "coherence", "a\0b🌍"];
string[] reference = File.ReadAllLines(args[0]);
if (reference.Length != values.Length)
{
    throw new InvalidDataException("Unexpected Java vector count.");
}

// Select the encoding by inspecting the Java probe, independently of the server version.
var probe = PofBinary.Unwrap(Convert.FromHexString(reference[^1]), out _);
var encoding = probe.Contains((byte)0xc0) ? PofStringEncoding.ModifiedUtf8 : PofStringEncoding.Utf8;
using var output = File.CreateText(args[1]);
for (int i = 0; i < values.Length; i++)
{
    byte[] key = Convert.FromHexString(reference[i]);
    var raw = PofBinary.Unwrap(key, out int? decoration);
    if (decoration != -12345 || !Equals(PofScalar.Deserialize(raw), values[i]))
    {
        throw new InvalidDataException($"Incorrect Java key or scalar at vector {i}.");
    }

    byte[] encoded = PofBinary.Wrap(PofScalar.Serialize(values[i], encoding), -12345);
    if (!key.AsSpan().SequenceEqual(encoded))
    {
        throw new InvalidDataException($"Java and .NET bytes differ at vector {i}.");
    }
    output.WriteLine(Convert.ToHexString(encoded));
}
Console.WriteLine($"{identity} matched {values.Length} decorated Java keys using {encoding}.");
