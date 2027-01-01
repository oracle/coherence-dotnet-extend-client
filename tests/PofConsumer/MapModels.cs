/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

namespace Oracle.Coherence.Tests.PofConsumer;

internal static class MapModels
{
    internal static void Edit(string input, string output, PofStringEncoding encoding)
    {
        var tracked = PofContext.CreateBuilder().WithStringEncoding(encoding)
            .Register<Entry>(7400).EnableReferences(maxReferences: 2).Build();
        var older = PofContext.CreateBuilder().WithStringEncoding(encoding)
            .Register<Older>(7401, version: 1).Build();
        var records = File.ReadAllLines(input);
        if (records.Length != 4)
        {
            throw new InvalidDataException("Expected four Java map vectors.");
        }
        var empty = Read<PofMap>(tracked, records[0]);
        var metadata = Read<PofMap>(tracked, records[1]);
        var graph = Read<PofMap>(tracked, records[2]);
        var future = Read<Older>(older, records[3]);
        if (empty.Count != 0 || future.Label != "before" || future.Count != 3
            || future.Evolution.GetDataVersion(7401) != 4)
        {
            throw new InvalidDataException("Incorrect empty map or future schema.");
        }

        EditMetadata(metadata);
        EditGraph(graph);
        future.Label = "after";
        future.Count = 29;
        File.WriteAllLines(output, [
            Encode(tracked, empty), Encode(tracked, metadata), Encode(tracked, graph), Encode(older, future)
        ]);
    }

    private static T Read<T>(PofContext context, string hex) where T : class
    {
        var bytes = PofBinary.Unwrap(Convert.FromHexString(hex), out _);
        var value = context.Deserialize<T>(bytes) ?? throw new InvalidDataException("Missing Java map vector.");
        if (!bytes.SequenceEqual(context.Serialize(value)))
        {
            throw new InvalidDataException($"Re-encoded {typeof(T)} differs from Java's map bytes.");
        }
        return value;
    }

    private static string Encode(PofContext context, object value) =>
        Convert.ToHexString(PofBinary.Wrap(context.Serialize(value)));

    private static void EditMetadata(PofMap map)
    {
        if (map.Count != 15 || map[null] is not "source"
            || !map.TryGetValue("stored-null", out var value) || value != null
            || map.ContainsKey("added") || map["nested"] is not (List<object?> and [null, PofMap child])
            || child["text"] is not "a\0b🌍")
        {
            throw new InvalidDataException("Incorrect map presence, null or nested value.");
        }
        if (map[1] is not "int" || map[1L] is not "long"
            || map[0.0] is not "double+" || map[-0.0] is not "double-"
            || map[0.0f] is not "float+" || map[-0.0f] is not "float-"
            || map[float.NaN] is not "float NaN" || map[double.NaN] is not "double NaN")
        {
            throw new InvalidDataException("Lost numeric map key distinctions.");
        }
        map[null] = "edited";
        map.Add("added", 999L);
    }

    private static void EditGraph(PofMap graph)
    {
        if (graph["root"] is not Entry parent || graph["alias"] is not Entry child
            || graph["links"] is not PofMap links || child.Label != "child"
            || !ReferenceEquals(parent.Fields["first"], child) || parent.Selected != child
            || !ReferenceEquals(child.Fields[null], parent) || !ReferenceEquals(child.Fields["self"], child)
            || links == parent.Fields || !ReferenceEquals(links["first"], child))
        {
            throw new InvalidDataException("Incorrect model or map identity.");
        }
        child.Label = "edited";
    }

    private sealed class Entry : IPortableObject
    {
        public string? Label { get; set; }
        public PofMap Fields { get; private set; } = new();
        public Entry? Selected { get; private set; }

        public void ReadExternal(IPofReader reader)
        {
            Label = reader.ReadString(0);
            Fields = reader.ReadObject(1) as PofMap ?? throw new InvalidDataException("Missing model map.");
            Selected = (Entry?)reader.ReadObject(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Label);
            writer.WriteObject(1, Fields);
            writer.WriteObject(2, Selected);
        }
    }

    private sealed class Older : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Label { get; set; }
        public int Count { get; set; }

        public void ReadExternal(IPofReader reader)
        {
            Label = reader.ReadString(0);
            Count = reader.ReadInt32(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Label);
            writer.WriteInt32(2, Count);
        }
    }
}
