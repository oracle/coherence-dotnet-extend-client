/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Query;
using Tangosol.Util;
using Tangosol.Util.Extractor;
using Tangosol.Util.Filter;

namespace Oracle.Coherence.Client;

/// <summary>Build fresh, identical POF filters and extractors for both providers.</summary>
internal static class CacheQueries
{
    internal static IValueExtractor Extract(Projection projection) =>
        projection.Name is { } name ? new UniversalExtractor(name) : IdentityExtractor.Instance;

    internal static IFilter Create(FilterDefinition definition) => definition switch
    {
        FilterDefinition.MatchAll => AlwaysFilter.Instance,
        Comparison comparison => Compare(Extract(comparison.Extractor), comparison.Op, comparison.Value),
        Conjunction and => new AndFilter(Create(and.Left), Create(and.Right)),
        Disjunction or => new OrFilter(Create(or.Left), Create(or.Right)),
        Negation not => new NotFilter(Create(not.Inner)),
        _ => throw new NotSupportedException("Unknown filter definition.")
    };

    private static IFilter Compare(IValueExtractor extractor, Relation relation, object? value) => relation switch
    {
        // Some CE releases dereference a null comparison operand when formatting query statistics.
        Relation.Equal when value is null => new IsNullFilter(extractor),
        Relation.NotEqual when value is null => new IsNotNullFilter(extractor),
        Relation.Equal => new EqualsFilter(extractor, value),
        Relation.NotEqual => new NotEqualsFilter(extractor, value),
        Relation.Matches => new RegexFilter(extractor, (string)value!),
        Relation.Greater => new GreaterFilter(extractor, (IComparable)value!),
        Relation.GreaterOrEqual => new GreaterEqualsFilter(extractor, (IComparable)value!),
        Relation.Less => new LessFilter(extractor, (IComparable)value!),
        Relation.LessOrEqual => new LessEqualsFilter(extractor, (IComparable)value!),
        _ => throw new NotSupportedException("Unknown comparison.")
    };
}
