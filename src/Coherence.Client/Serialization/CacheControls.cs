/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Pof;
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Client.Serialization;

/// <summary>Write the server-owned controls from coherence-pof-config.xml, outside the user's registry.</summary>
internal sealed class CacheControls(CacheCodec codec)
{
    // Each control starts a new user type at version zero. Write the properties required
    // by the request and leave optional page, comparator, anchor and target fields at default.
    private enum Id
    {
        Count = 28, LongSum = 38, Identity = 52, Always = 61, And = 62, Equal = 68,
        GreaterOrEqual = 69, Greater = 70, IsNotNull = 73, IsNull = 74,
        LessOrEqual = 75, Less = 76, Limit = 78,
        NotEqual = 81, Not = 82, Or = 83, Present = 84, Composite = 90, Conditional = 91,
        Put = 92, Remove = 94, Extract = 95, Increment = 96, Multiply = 97, Universal = 192,
        FragmentExtractor = 195, Regex = 201
    }

    internal static byte[] Always() => Write(Id.Always);

    internal static byte[] Extract(Projection projection) => projection.Name is { } property
        ? Write(Id.Universal, PofScalar.Serialize(property)) : Write(Id.Identity);

    internal static byte[] Aggregate(AggregateKind kind) => kind switch
    {
        AggregateKind.Count => Write(Id.Count),
        AggregateKind.LongSum => Write(Id.LongSum, PofScalar.Serialize(false), Write(Id.Identity)),
        _ => throw new NotSupportedException($"Unknown aggregation {kind}.")
    };

    internal byte[] Limit(FilterDefinition filter, int count)
    {
        // Only the outermost PartitionedFilter selects the partitions on Java.
        var selection = filter as PartitionSelection;
        var predicate = Filter(selection?.Inner ?? filter, selection == null ? 0 : 1);
        var page = Write(Id.Limit, predicate, PofScalar.Serialize(count));
        return selection == null ? page : PartitionControls.Wrap(selection, page);
    }

    internal byte[] Filter(FilterDefinition definition, int depth = 0)
    {
        PofProperties.CheckDepth(depth);
        return definition switch
        {
            FilterDefinition.MatchAll => Always(),
            // Use the dedicated filters so Java can render slow-query statistics for a null predicate.
            Comparison { Op: Relation.Equal, Value: null } test => Write(Id.IsNull, Extract(test.Extractor)),
            Comparison { Op: Relation.NotEqual, Value: null } test => Write(Id.IsNotNull, Extract(test.Extractor)),
            Comparison test => Write(ComparisonId(test.Op), Extract(test.Extractor), codec.Serialize(test.Value)),
            Conjunction and => Write(Id.And, Sequence(Filter(and.Left, depth + 2), Filter(and.Right, depth + 2))),
            Disjunction or => Write(Id.Or, Sequence(Filter(or.Left, depth + 2), Filter(or.Right, depth + 2))),
            Negation not => Write(Id.Not, Filter(not.Inner, depth + 1)),
            PartitionSelection selection when depth == 0 =>
                PartitionControls.Wrap(selection, Filter(selection.Inner, depth + 1)),
            _ => throw new NotSupportedException("Unknown filter definition.")
        };
    }

    private static Id ComparisonId(Relation op) => op switch
    {
        Relation.Equal => Id.Equal,
        Relation.NotEqual => Id.NotEqual,
        Relation.Matches => Id.Regex,
        Relation.Greater => Id.Greater,
        Relation.GreaterOrEqual => Id.GreaterOrEqual,
        Relation.Less => Id.Less,
        Relation.LessOrEqual => Id.LessOrEqual,
        _ => throw new NotSupportedException("Unknown comparison.")
    };

    internal byte[] Mutation(CacheValue<object?> expected, CacheValue<object?> replacement)
    {
        var present = Write(Id.Present);
        var match = expected.Found
            ? Write(Id.And, Sequence(present, Write(Id.Equal, Write(Id.Identity), codec.Serialize(expected.Value))))
            : Write(Id.Not, present);
        var change = replacement.Found
            ? Write(Id.Put, Always(), codec.Serialize(replacement.Value))
            : Write(Id.Remove, Always());
        return Guard(match, change);
    }

    internal static byte[] Processor(ProcessorDefinition definition)
    {
        var operation = definition switch
        {
            ExtractValue read => Write(Id.Extract, Extract(read.Projection)),
            ExtractFragment fragment => Write(Id.Extract, Write(Id.FragmentExtractor,
                Container(PofTags.Collection, [Extract(fragment.First), Extract(fragment.Second)]))),
            IncrementValue add => Numeric(Id.Increment, add.Delta, add.ReturnPrevious),
            MultiplyValue multiply => Numeric(Id.Multiply, multiply.Factor, multiply.ReturnPrevious),
            _ => throw new NotSupportedException("Unknown processor definition.")
        };
        return Guard(Write(Id.Present), operation);
    }

    internal static byte[] Batch(ProcessorDefinition definition) =>
        Write(Id.Composite, Sequence(Processor(definition)));

    private static byte[] Numeric(Id id, long operand, bool previous) =>
        Write(id, PofScalar.Serialize(null), PofScalar.Serialize(operand), PofScalar.Serialize(previous));

    // A failed condition yields null. A successful invocation always yields a single-element array.
    private static byte[] Guard(byte[] predicate, byte[] processor) =>
        Write(Id.Conditional, predicate, Write(Id.Composite, Sequence(processor)));

    private static byte[] Write(Id id, params byte[][] fields)
    {
        var model = new PofProperties((int)id, 0);
        for (int index = 0; index < fields.Length; index++)
        {
            model.Fields.Add(index, fields[index]);
        }
        return model.Encode();
    }

    private static byte[] Sequence(params byte[][] elements) => Container(PofTags.Array, elements);

    private static byte[] Container(int type, byte[][] elements)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        PackedInteger.Write(writer, type);
        PackedInteger.Write(writer, elements.Length);
        foreach (var value in elements)
        {
            writer.Write(value);
        }
        return buffer.ToArray();
    }
}
