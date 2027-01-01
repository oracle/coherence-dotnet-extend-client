/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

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
            bool cyclic = i == 1;
            var bytes = PofBinary.Unwrap(Convert.FromHexString(source[i]), out _);
            var graph = context.Deserialize<Graph>(bytes)!;
            if (graph.First?.Label != "same" || graph.Distinct == null || !graph.First.Equals(graph.Distinct)
                || ReferenceEquals(graph.First, graph.Distinct) || !ReferenceEquals(graph.First, graph.Alias)
                || !ReferenceEquals(graph.First, graph.Distinct.Next)
                || !ReferenceEquals(graph.First.Next, cyclic ? graph.First : null)
                || !ReferenceEquals(graph.First.Parent, cyclic ? graph : null)
                || !ReferenceEquals(graph.Distinct.Parent, cyclic ? graph : null))
            {
                throw new InvalidDataException("Java object identity was not preserved.");
            }
            if (!bytes.SequenceEqual(context.Serialize(graph)))
            {
                throw new InvalidDataException("Re-encoded graph differs from Java's reference bytes.");
            }

            graph.Alias!.Label = "edited";
            edited.WriteLine(Convert.ToHexString(PofBinary.Wrap(context.Serialize(graph))));
        }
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
