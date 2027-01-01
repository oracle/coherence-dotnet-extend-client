/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;

using Tangosol.IO.Pof;
using Tangosol.Net.Partition;

namespace Tangosol.Util.Filter
{
    /// <summary>
    /// Restricts a remote query to the selected partitions of a partitioned cache.
    /// Use as the outermost filter, with the partition count of the target service.
    /// </summary>
    public sealed class PartitionedFilter : IFilter, IPortableObject
    {
        /// <summary>Construct a filter for POF deserialization.</summary>
        public PartitionedFilter()
        {}

        /// <summary>Apply the wrapped filter only in the selected partitions.</summary>
        public PartitionedFilter(IFilter filter, PartitionSet partitions)
        {
            ArgumentNullException.ThrowIfNull(filter);
            ArgumentNullException.ThrowIfNull(partitions);
            if (filter is PartitionedFilter)
            {
                throw new ArgumentException("A partitioned filter cannot wrap another partitioned filter.", nameof(filter));
            }
            if (partitions.PartitionCount == 0)
            {
                throw new ArgumentException("The service's partition count is required.", nameof(partitions));
            }
            Filter = filter;
            Partitions = partitions;
        }

        /// <summary>The predicate to evaluate within each partition.</summary>
        public IFilter Filter { get; private set; }

        /// <summary>The set of partitions to query.</summary>
        public PartitionSet Partitions { get; private set; }

        /// <summary>
        /// Local evaluation cannot determine partition membership from a value.
        /// </summary>
        public bool Evaluate(object o)
        {
            throw new NotSupportedException("Partition selection requires a remote partitioned cache query.");
        }

        /// <summary>Read the predicate and partition set from POF.</summary>
        public void ReadExternal(IPofReader reader)
        {
            Filter = (IFilter) reader.ReadObject(0);
            Partitions = (PartitionSet) reader.ReadObject(1);
        }

        /// <summary>Write the predicate and partition set using the Java wire format.</summary>
        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteObject(0, Filter);
            writer.WriteObject(1, Partitions);
        }
    }
}
