/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

namespace Oracle.Coherence.Tests.PofConsumer;

internal static class ReferenceModels
{
    internal static void Edit(string input, string output)
    {
        var context = PofContext.CreateBuilder()
            .Register<Graph>(7200)
            .Register<Node>(7201)
            .EnableReferences(maxReferences: 3)
            .Build();

        string[] source = File.ReadAllLines(input);
        if (source.Length != 2)
        {
            throw new InvalidDataException("Expected shared and cyclic Java POF graphs.");
        }

        using var edited = File.CreateText(output);
        for (int i = 0; i < source.Length; i++)
        {
            var bytes = PofBinary.Unwrap(Convert.FromHexString(source[i]), out _);
            var graph = context.Deserialize<Graph>(bytes) ?? throw new InvalidDataException("Missing graph.");
            var alias = ValidateIdentity(graph, cyclic: i == 1);
            if (!bytes.SequenceEqual(context.Serialize(graph)))
            {
                throw new InvalidDataException("Re-encoded graph differs from Java's reference bytes.");
            }

            alias.Label = "edited";
            edited.WriteLine(Convert.ToHexString(PofBinary.Wrap(context.Serialize(graph))));
        }
    }

    private static Node ValidateIdentity(Graph graph, bool cyclic)
    {
        var first = graph.First;
        var alias = graph.Alias;
        var distinct = graph.Distinct;
        if (first?.Label != "same" || distinct == null || !first.Equals(distinct)
            || ReferenceEquals(first, distinct) || alias == null || !ReferenceEquals(first, alias)
            || !ReferenceEquals(first, distinct.Next))
        {
            throw new InvalidDataException("Java object identity was not preserved.");
        }
        var expectedParent = cyclic ? graph : null;
        var expectedNext = cyclic ? first : null;
        if (!ReferenceEquals(first.Next, expectedNext) || !ReferenceEquals(first.Parent, expectedParent)
            || !ReferenceEquals(distinct.Parent, expectedParent))
        {
            throw new InvalidDataException("Incorrect Java parent or cycle.");
        }
        return alias;
    }

    private sealed class Graph : IPortableObject
    {
        public Node? First { get; private set; }
        public Node? Alias { get; private set; }
        public Node? Distinct { get; private set; }

        public void ReadExternal(IPofReader reader)
        {
            First = (Node?)reader.ReadObject(0);
            Alias = (Node?)reader.ReadObject(1);
            Distinct = (Node?)reader.ReadObject(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteObject(0, First);
            writer.WriteObject(1, Alias);
            writer.WriteObject(2, Distinct);
        }
    }

    private sealed class Node : IPortableObject
    {
        public string? Label { get; set; }
        public Node? Next { get; private set; }
        public Graph? Parent { get; private set; }

        public void ReadExternal(IPofReader reader)
        {
            Label = reader.ReadString(0);
            Next = (Node?)reader.ReadObject(1);
            Parent = (Graph?)reader.ReadObject(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Label);
            writer.WriteObject(1, Next);
            writer.WriteObject(2, Parent);
        }

        public override bool Equals(object? other) => other is Node node && node.Label == Label;
        public override int GetHashCode() => Label?.GetHashCode() ?? 0;
    }
}
