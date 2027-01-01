/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#if GRPC
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Pof;
using ParcelModel;

namespace ProviderConsumer;

/// <summary>Exercise an older generated model with no classic or Extend assemblies installed.</summary>
internal static class StandaloneParcel
{
    internal static async Task VerifyAsync(Uri endpoint, string input, string output)
    {
        var registry = PofContext.CreateBuilder()
            .RegisterPortableType<Asset>().RegisterPortableType<Parcel>().Build();
        await VerifyOptionsAsync(endpoint, registry);
        await using var session = await Coherence.CreateBuilder()
            .UseGrpc(endpoint, o => o.PofContext = registry).ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await VerifyMapAsync(session, token);
        await using var cache = await session.GetCacheAsync<Asset, Parcel>($"grpc-pof-{Guid.NewGuid():N}", token);
        var key = new Asset { Name = "shipment", Number = 9_000_000_001L };
        var parcel = registry.Deserialize<Parcel>(File.ReadAllBytes(input))
            ?? throw new InvalidDataException("Expected the newer Java parcel.");
        try
        {
            await cache.PutAsync(key, parcel, token);
            var stored = (await cache.GetAsync(new Asset { Name = key.Name, Number = key.Number }, token)).Value;
            if (stored is not { Name: "original", Weight: 12, Insured: true })
            {
                throw new InvalidDataException("Could not read the Java parcel by composite key.");
            }
            stored.Name = "updated";
            stored.Weight = 29;
            await cache.PutAsync(key, stored, token);
            var result = await cache.InvokeAsync(key, Processors.Extract(Extractors.Identity<Parcel>()), token);
            var row = (await cache.QueryAsync(Filters.Always<Parcel>(), 1, token)).Single();
            if (!result.Found || result.Value?.Name != "updated" || row.Value.Weight != 29 || row.Key.Number != key.Number)
            {
                throw new InvalidDataException("Standalone processor or query lost a portable model.");
            }
            File.WriteAllBytes(output, registry.Serialize(result.Value));
        }
        finally
        {
            await cache.RemoveAsync(key, token);
        }
        Console.WriteLine("Verified standalone gRPC composite key, typed model and processor without Coherence.dll.");
    }

    private static async Task VerifyMapAsync(ICoherenceSession session, CancellationToken token)
    {
        await using var cache = await session.GetCacheAsync<int, PofMap>($"grpc-map-{Guid.NewGuid():N}", token);
        var value = new PofMap
        {
            [null] = null,
            [42] = "int",
            [42L] = "long",
            ["nested"] = new PofMap { ["number"] = 9_000_000_001L }
        };
        try
        {
            await cache.PutAsync(1, value, token);
            var stored = await cache.GetAsync(1, token);
            var extracted = await cache.InvokeAsync(1, Processors.Extract(Extractors.Identity<PofMap>()), token);
            foreach (var result in new[] { stored, extracted })
            {
                if (!result.Found || result.Value is not { Count: 4 } map ||
                    !map.TryGetValue(null, out var present) || present != null ||
                    map[42] is not "int" || map[42L] is not "long" ||
                    map["nested"] is not PofMap nested || nested["number"] is not 9_000_000_001L)
                {
                    throw new InvalidDataException("Lost a null mapping, numeric key type or nested POF map.");
                }
            }
        }
        finally
        {
            await cache.RemoveAsync(1, token);
        }
        Console.WriteLine("Verified nullable and typed POF map keys through standalone gRPC and a Java processor.");
    }

    private static async Task VerifyOptionsAsync(Uri endpoint, PofContext registry)
    {
        try
        {
            Coherence.CreateBuilder().UseGrpc(endpoint, options =>
            {
                options.PofContext = registry;
                options.PofConfiguration = "classic.xml";
            });
            throw new InvalidDataException("Conflicting POF options were accepted.");
        }
        catch (ArgumentException error) when (error.ParamName == "configure")
        {
            // Validation precedes network and registry access.
        }

        try
        {
            await using var unexpected = await Coherence.CreateBuilder()
                .UseGrpc(endpoint, options => options.PofConfiguration = "classic.xml").ConnectAsync();
            throw new InvalidDataException("Missing classic adapter was silently ignored.");
        }
        catch (NotSupportedException error) when (error.Message.Contains("Coherence.Client.Extend"))
        {
            // The XML option requires the explicitly installed compatibility adapter.
        }
    }
}
#endif
