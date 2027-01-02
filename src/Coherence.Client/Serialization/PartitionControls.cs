/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Pof;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Client.Serialization;

internal static class PartitionControls
{
    // Java PartitionSet.readExternal(PofReader) accepts MARKED_MANY for every density.
    // Keep the same long-array representation as the classic Extend serializer.
    internal static byte[] Wrap(PartitionSelection selection, byte[] predicate)
    {
        var words = new long[(selection.Count + 63) >> 6];
        foreach (int partition in selection.Selected)
        {
            words[partition >> 6] |= 1L << (partition & 63);
        }
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        PackedInteger.Write(writer, PofTags.UniformArray);
        PackedInteger.Write(writer, PofTags.Int64);
        PackedInteger.Write(writer, words.Length);
        foreach (long word in words)
        {
            PackedInteger.Write(writer, word);
        }

        var partitions = new PofProperties(171, 0); // com.tangosol.net.partition.PartitionSet
        partitions.Fields.Add(0, PofScalar.Serialize(selection.Count));
        partitions.Fields.Add(1, PofScalar.Serialize(2)); // MARKED_MANY
        partitions.Fields.Add(3, buffer.ToArray());
        var filter = new PofProperties(202, 0); // com.tangosol.util.filter.PartitionedFilter
        filter.Fields.Add(0, predicate);
        filter.Fields.Add(1, partitions.Encode());
        return filter.Encode();
    }
}
