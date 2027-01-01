/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

namespace Oracle.Coherence.Tests.PofConsumer;

internal static class SequenceModels
{
    internal static void Edit(string input, string output, PofStringEncoding encoding)
    {
        var context = PofContext.CreateBuilder()
            .WithStringEncoding(encoding)
            .Register<Entry>(7300)
            .EnableReferences(maxReferences: 1)
            .Build();
        var records = File.ReadAllLines(input);
        if (records.Length != 5)
        {
            throw new InvalidDataException("Expected five Java sequence vectors.");
        }
        using var writer = File.CreateText(output);
        for (int i = 0; i < records.Length; i++)
        {
            var bytes = PofBinary.Unwrap(Convert.FromHexString(records[i]), out _);
            var value = context.Deserialize(bytes);
            if (!bytes.SequenceEqual(context.Serialize(value)))
            {
                throw new InvalidDataException($"Java sequence {i} could not be reproduced byte for byte.");
            }
            CheckAndEdit(i, value);
            writer.WriteLine(Convert.ToHexString(PofBinary.Wrap(context.Serialize(value))));
        }
    }

    private static void CheckAndEdit(int index, object? value)
    {
        switch (index, value)
        {
            case (0, object?[] and [null]):
            case (1, object?[] and [null, true, 1, 0L, object?[] { Length: 0 }, "a\0b🌍"]):
            case (2, List<object?> and ["list", null, List<object?> { Count: 0 }, object?[] and [1, false]]):
                return;
            case (3, object?[] and [Entry first, List<object?> and [Entry nested, null], Entry alias]):
                CheckEntry(first, nested, alias);
                return;
            case (4, List<object?> and [Entry item, object?[] and [Entry inner], Entry last]):
                CheckEntry(item, inner, last);
                return;
            default:
                throw new InvalidDataException($"Unexpected shape of Java sequence {index}.");
        }
    }

    private static void CheckEntry(Entry first, Entry nested, Entry alias)
    {
        if (first.Label != "source" || first != nested || first != alias
            || first.Data is not [Entry owner, null, 42L] || first != owner
            || first.Links is not [Entry link, object?[] copy] || first != link
            || ReferenceEquals(copy, first.Data) || copy[0] != first)
        {
            throw new InvalidDataException("Java sequence lost shared model identity.");
        }
        alias.Label = "edited";
    }

    private sealed class Entry : IPortableObject
    {
        public string? Label { get; set; }
        public object?[]? Data { get; private set; }
        public List<object?>? Links { get; private set; }

        public void ReadExternal(IPofReader reader)
        {
            Label = reader.ReadString(0);
            Data = (object?[]?)reader.ReadObject(1);
            Links = (List<object?>?)reader.ReadObject(2);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteString(0, Label);
            writer.WriteObject(1, Data);
            writer.WriteObject(2, Links);
        }
    }
}
