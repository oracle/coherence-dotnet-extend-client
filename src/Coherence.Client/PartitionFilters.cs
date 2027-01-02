/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Client.Query;

/// <summary>Restrict a typed server predicate to selected partitions of a partitioned cache.</summary>
public static class PartitionFilters
{
    /// <summary>Apply the predicate only in the specified zero-based service partitions.</summary>
    /// <param name="filter">The complete value predicate, including any logical operators.</param>
    /// <param name="partitionCount">The target service's configured partition count, from 1 to 32767.</param>
    /// <param name="partitions">One or more partition IDs. Duplicate IDs have no effect.</param>
    /// <remarks>
    /// This selection must be the outermost filter. It can be reused across bounded queries and
    /// one-shot aggregations. A partition number is specific to a cache service and its key strategy.
    /// </remarks>
    public static Filter<TValue> InPartitions<TValue>(this Filter<TValue> filter,
        int partitionCount, params int[] partitions)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partitionCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(partitionCount, (int)short.MaxValue);
        if (partitions.Length == 0)
        {
            throw new ArgumentException("Select at least one partition.", nameof(partitions));
        }

        var selected = new HashSet<int>();
        foreach (int partition in partitions)
        {
            if ((uint)partition >= (uint)partitionCount)
            {
                throw new ArgumentOutOfRangeException(nameof(partitions), partition,
                    $"Partition IDs must be in the range 0 to {partitionCount - 1}.");
            }
            selected.Add(partition);
        }
        return new(new PartitionSelection(filter.Predicate, partitionCount, selected.ToArray()));
    }
}

internal sealed record PartitionSelection(FilterDefinition Inner, int Count, int[] Selected) : FilterDefinition;
