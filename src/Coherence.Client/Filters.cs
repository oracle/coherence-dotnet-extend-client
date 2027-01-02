/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

namespace Oracle.Coherence.Client.Query;

/// <summary>Portable extractors used by server filters and indexes.</summary>
public static class Extractors
{
    /// <summary>Select the entire cache value.</summary>
    public static Extractor<TValue, TValue> Identity<TValue>() => new(new Projection(null));

    /// <summary>Select a single Java property by its server-side name.</summary>
    /// <remarks>The caller supplies the type of the extracted property. No CLR delegate is shipped.</remarks>
    public static Extractor<TValue, TProperty> Property<TValue, TProperty>(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(c => char.IsWhiteSpace(c) || c is '.' or '(' or ')'))
        {
            throw new ArgumentException("Specify one property name without a path or method call.", nameof(name));
        }
        return new(new Projection(name));
    }
}

/// <summary>A typed selection from a cache value. The server performs comparisons.</summary>
public sealed class Extractor<TValue, TProperty>
{
    internal Extractor(Projection projection) => Projection = projection;
    internal Projection Projection { get; }

    /// <summary>Match equal values, including a stored null.</summary>
    public Filter<TValue> EqualTo(TProperty value) => new(new Comparison(Projection, Relation.Equal, value));

    /// <summary>Match unequal values, including comparisons against null.</summary>
    public Filter<TValue> NotEqualTo(TProperty value) => new(new Comparison(Projection, Relation.NotEqual, value));

    /// <summary>Match the entire extracted value against a Java regular expression on the server.</summary>
    /// <remarks>Java applies Pattern.matches to String.valueOf, including "null" for a null value.
    /// The server compiles the original pattern when it evaluates the filter.</remarks>
    public Filter<TValue> Matches(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return new(new Comparison(Projection, Relation.Matches, pattern));
    }

    /// <summary>Match values strictly greater than the supplied bound.</summary>
    public Filter<TValue> GreaterThan(TProperty value) => Compare(Relation.Greater, value);

    /// <summary>Match values greater than or equal to the supplied bound.</summary>
    public Filter<TValue> AtLeast(TProperty value) => Compare(Relation.GreaterOrEqual, value);

    /// <summary>Match values strictly less than the supplied bound.</summary>
    public Filter<TValue> LessThan(TProperty value) => Compare(Relation.Less, value);

    /// <summary>Match values less than or equal to the supplied bound.</summary>
    public Filter<TValue> AtMost(TProperty value) => Compare(Relation.LessOrEqual, value);

    private Filter<TValue> Compare(Relation relation, TProperty value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is not IComparable)
        {
            throw new ArgumentException("An ordered comparison requires a comparable bound.", nameof(value));
        }
        return new(new Comparison(Projection, relation, value));
    }
}

/// <summary>Server predicates reusable across queries and aggregations.</summary>
public static class Filters
{
    /// <summary>Match every mapping, including null-valued entries.</summary>
    public static Filter<TValue> Always<TValue>() => new(FilterDefinition.All);
}

/// <summary>A server-side predicate on cache values.</summary>
public sealed class Filter<TValue>
{
    internal Filter(FilterDefinition definition) => Definition = definition;
    internal FilterDefinition Definition { get; }

    // Java recognizes routing constraints only at the root of the predicate tree.
    internal FilterDefinition Predicate => Definition is PartitionSelection
        ? throw new InvalidOperationException("Combine predicates before selecting partitions.")
        : Definition;

    /// <summary>Match entries satisfying this predicate and the other predicate.</summary>
    public Filter<TValue> And(Filter<TValue> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(new Conjunction(Predicate, other.Predicate));
    }

    /// <summary>Match entries satisfying either predicate.</summary>
    public Filter<TValue> Or(Filter<TValue> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(new Disjunction(Predicate, other.Predicate));
    }

    /// <summary>Reverse the predicate.</summary>
    public Filter<TValue> Not() => new(new Negation(Predicate));
}

// Keep protocol and serializer dependencies in the adapters. Build a fresh
// POF tree for each request, including the mutable page state of LimitFilter.
internal readonly record struct Projection(string? Name);
internal enum Relation { Equal, NotEqual, Greater, GreaterOrEqual, Less, LessOrEqual, Matches }
internal abstract record FilterDefinition
{
    internal sealed record MatchAll : FilterDefinition;
    internal static readonly FilterDefinition All = new MatchAll();
}
internal sealed record Comparison(Projection Extractor, Relation Op, object? Value) : FilterDefinition;
internal sealed record Conjunction(FilterDefinition Left, FilterDefinition Right) : FilterDefinition;
internal sealed record Disjunction(FilterDefinition Left, FilterDefinition Right) : FilterDefinition;
internal sealed record Negation(FilterDefinition Inner) : FilterDefinition;
