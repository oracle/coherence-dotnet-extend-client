/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

namespace Oracle.Coherence.Client.Serialization;

/// <summary>One raw POF context per session. The cache envelope belongs to the transport.</summary>
internal abstract class CacheCodec
{
    internal abstract byte[] Serialize(object? value);
    internal abstract object? Deserialize(ReadOnlySpan<byte> payload);
}

internal sealed class StandaloneCodec(PofContext context) : CacheCodec
{
    internal override byte[] Serialize(object? value) => context.Serialize(value);
    internal override object? Deserialize(ReadOnlySpan<byte> payload) => context.Deserialize(payload);
}
