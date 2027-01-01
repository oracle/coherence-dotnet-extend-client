/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Tangosol.Net.Cache;
using Tangosol.Util;
using Tangosol.Util.Extractor;
using Tangosol.Util.Filter;
using Tangosol.Util.Processor;

namespace Oracle.Coherence.Client;

/// <summary>Build the same atomic entry processor for both POF providers.</summary>
internal static class ConditionalMutation
{
    /// <summary>Absence is independent of the value on both sides of a mutation.</summary>
    internal static IEntryProcessor Create(CacheValue<object?> expected, CacheValue<object?> replacement)
    {
        IFilter condition = expected.Found
            ? new AndFilter(PresentFilter.Instance, new EqualsFilter(IdentityExtractor.Instance, expected.Value))
            : new NotFilter(PresentFilter.Instance);
        IEntryProcessor change = replacement.Found
            ? new ConditionalPut(AlwaysFilter.Instance, replacement.Value)
            : new ConditionalRemove(AlwaysFilter.Instance);

        // Both mutations return null on success. Wrap the result in a one-element
        // array so only a failed precondition returns null, even on a stored null.
        return new ConditionalProcessor(condition, new CompositeProcessor([change]));
    }

    /// <summary>Never report a failed condition for an invalid mutation response.</summary>
    internal static bool Applied(object? result) => result switch
    {
        null => false,
        object?[] { Length: 1 } values when values[0] is null => true,
        _ => throw new InvalidDataException("Invalid conditional mutation response.")
    };
}
