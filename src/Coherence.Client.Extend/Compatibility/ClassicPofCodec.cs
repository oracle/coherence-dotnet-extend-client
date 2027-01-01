/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Serialization;
using Tangosol.IO;
using Tangosol.IO.Pof;

namespace Oracle.Coherence.Client.Extend.Compatibility;

/// <summary>Optional XML registry for applications sharing their classic CLR models with gRPC.</summary>
internal sealed class ClassicPofCodec : CacheCodec
{
    private readonly ConfigurablePofContext _context;

    public ClassicPofCodec(string configuration) =>
        _context = ConfigurablePofContext.CreateIsolated(configuration, _ => { });

    internal override byte[] Serialize(object? value)
    {
        using var output = new MemoryStream();
        using var writer = new DataWriter(output);
        _context.Serialize(writer, value);
        return output.ToArray();
    }

    internal override object? Deserialize(ReadOnlySpan<byte> payload)
    {
        using var reader = new DataReader(new MemoryStream(payload.ToArray(), writable: false));
        return _context.Deserialize(reader);
    }
}
