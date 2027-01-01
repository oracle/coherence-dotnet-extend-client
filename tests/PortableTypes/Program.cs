/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Older = Model.v1;
using Newer = Model.v2;

namespace PortableModels.Tests;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var context = new SimplePofContext();
        context.RegisterUserType(8101, typeof(Older.Asset), new PortableTypeSerializer(8101, typeof(Older.Asset)));
        context.RegisterUserType(8103, typeof(Older.Parcel), new PortableTypeSerializer(8103, typeof(Older.Parcel)));
        using var input = new DataReader(File.OpenRead(args[0]));
        var parcel = (Older.Parcel) context.Deserialize(input);
        if (parcel.Name != "original" || parcel.Number != 9000000001L || parcel.Weight != 12 || !parcel.Insured
            || parcel.GetEvolvable(8101).DataVersion != 3 || parcel.GetEvolvable(8102).DataVersion != 4
            || parcel.GetEvolvable(8103).DataVersion != 5)
        {
            throw new InvalidDataException("Unexpected fields or versions in the Java hierarchy.");
        }

        // Same type IDs, different CLR types and versions. Neither session can
        // depend on which one connects or first serializes an object.
        await using var oldSession = await Coherence.CreateBuilder()
            .UseExtend(args[2], o => o.RegisterPortableType<Older.Parcel>()).ConnectAsync();
        await using var newSession = await Coherence.CreateBuilder()
            .UseExtend(args[2], o => o.RegisterPortableType<Newer.Parcel>()).ConnectAsync();
        const string name = "dist-portable-models";
        var older = await oldSession.GetCacheAsync<string, Older.Parcel>(name);
        var newer = await newSession.GetCacheAsync<string, Newer.Parcel>(name);
        string key = Guid.NewGuid().ToString();
        try
        {
            // A freshly created old model has no Tracked level or later fields.
            await older.PutAsync(key, new Older.Parcel { Name = "old", Weight = 7 });
            var upgraded = (await newer.GetAsync(key)).Value!;
            if (upgraded.Name != "old" || upgraded.Weight != 7 || upgraded.Tracking != null
                || upgraded.Department != null || upgraded.Destination != null)
            {
                throw new InvalidDataException("Missing levels or fields must read as defaults.");
            }

            parcel.Name = "updated";
            await older.PutAsync(key, parcel);
            var visible = (await newer.GetAsync(key)).Value!;
            if (visible.Name != "updated" || visible.Tracking != "AB-42"
                || visible.Destination != "Zürich" || visible.Department != "engineering")
            {
                throw new InvalidDataException("Lost future data on a known or unknown hierarchy level.");
            }
            visible.Weight = 29;
            await newer.PutAsync(key, visible);
            await newSession.DisposeAsync();
            var result = (await older.GetAsync(key)).Value!;
            using var output = new DataWriter(File.Create(args[1]));
            context.Serialize(output, result);
        }
        finally
        {
            await older.RemoveAsync(key);
        }
    }
}
