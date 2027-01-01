/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#if INSTRUMENTED_MODELS
using Oracle.Coherence.Pof;
using Older = Model.v1;
using Newer = Model.v2;

namespace Oracle.Coherence.Tests.PofConsumer;

internal static class InstrumentedModels
{
    internal static void Edit(string input, string output, PofStringEncoding encoding)
    {
        var older = PofContext.CreateBuilder().WithStringEncoding(encoding)
            .RegisterPortableType<Older.Parcel>().Build();
        var newer = PofContext.CreateBuilder().WithStringEncoding(encoding)
            .RegisterPortableType<Newer.Parcel>()
            .RegisterPortableType<Newer.Destination>().Build();

        var source = File.ReadAllBytes(input);
        var parcel = older.Deserialize<Older.Parcel>(source)!;
        // Some stable Java instrumenters write the leaf version at all levels. Check the
        // actual bytes rather than replacing those versions with schema annotations.
        if (parcel.Name != "original" || parcel.Number != 9_000_000_001L || parcel.Weight != 12
            || !parcel.Insured || !source.AsSpan().SequenceEqual(older.Serialize(parcel)))
        {
            throw new InvalidDataException("Older generated model lost a Java field, level or data version.");
        }
        var state = parcel.Evolution;
        Console.WriteLine($"Java hierarchy versions {state.GetDataVersion(8101)}/" +
            $"{state.GetDataVersion(8102)}/{state.GetDataVersion(8103)} reproduced byte for byte.");

        var created = new Older.Parcel { Number = 42, Name = "new" };
        var upgraded = newer.Deserialize<Newer.Parcel>(older.Serialize(created))!;
        if (upgraded.Name != "new" || upgraded.Number != 42 || upgraded.Department != null
            || upgraded.Tracking != null || upgraded.Destination != null
            || upgraded.Evolution.GetDataVersion(8101) != 1 || upgraded.Evolution.GetDataVersion(8102) != null
            || upgraded.Evolution.GetDataVersion(8103) != 2)
        {
            throw new InvalidDataException("Missing Java model fields or hierarchy levels did not default.");
        }

        parcel.Name = "updated";
        var next = newer.Deserialize<Newer.Parcel>(older.Serialize(parcel))!;
        if (next.Name != "updated" || next.Department != "engineering"
            || next.Tracking != "AB-42" || next.Destination?.City != "Zürich"
            || next.Evolution.GetDataVersion(8101) != state.GetDataVersion(8101)
            || next.Evolution.GetDataVersion(8102) != state.GetDataVersion(8102)
            || next.Evolution.GetDataVersion(8103) != state.GetDataVersion(8103))
        {
            throw new InvalidDataException("Lost future properties on a known or unknown level.");
        }
        next.Weight = 29;
        File.WriteAllBytes(output, newer.Serialize(next));
    }
}
#endif
