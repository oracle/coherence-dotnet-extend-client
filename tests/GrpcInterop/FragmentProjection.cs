/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;

namespace GrpcInterop;

internal static class FragmentProjection
{
    internal static async Task VerifyAsync(ICoherenceSession extend, ICoherenceSession grpc)
    {
        string name = $"grpc-fragment-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var writer = await extend.GetCacheAsync<string, object?>(name, token);
        await using var reader = await grpc.GetCacheAsync<string, object?>(name, token);
        try
        {
            // Java UniversalExtractor resolves named map keys. No model registration
            // for the input or for com.tangosol.util.Fragment is needed by the reader.
            await writer.PutAsync("item", new Hashtable
            {
                ["city"] = "Boston", ["population"] = 1234L, ["unselected"] = "keep", ["nested"] = new object[] { 1 }
            }, token);
            await writer.PutAsync("empty", null, token);
            await CheckAsync(writer, token);
            await CheckAsync(reader, token);
            if ((await writer.GetAsync("item", token)).Value is not IDictionary row
                || row["unselected"] is not "keep" || (await writer.GetAsync("missing", token)).Found)
            {
                throw new InvalidDataException("Projection changed the underlying entries.");
            }
            Console.WriteLine("Verified typed Java fragment projections over Extend and gRPC.");
        }
        finally
        {
            await writer.RemoveAsync("item", token);
            await writer.RemoveAsync("empty", token);
        }
    }

    private static async Task CheckAsync(INamedCache<string, object?> cache, CancellationToken token)
    {
        var count = Extractors.Property<object?, long?>("population");
        var city = Extractors.Property<object?, string?>("city");
        var projection = Processors.Fragment(count, city);
        var found = await cache.InvokeAsync("item", projection, token);
        var empty = await cache.InvokeAsync("empty", projection, token);
        if (!found.Found || found.Value != (1234L, "Boston") || !empty.Found
            || empty.Value.First != null || empty.Value.Second != null
            || (await cache.InvokeAsync("missing", projection, token)).Found)
        {
            throw new InvalidDataException("Fragment scalar widths, null fields or presence were lost.");
        }
        var batch = await cache.InvokeAllAsync(["item", "missing", "empty", "item"],
            Processors.Fragment(city, count), token);
        if (batch.Count != 2 || batch["item"] != ("Boston", 1234L) || batch["empty"] != (null, null))
        {
            throw new InvalidDataException("Incorrect fragment projection order or batch presence.");
        }

        // A mismatched declaration must not cause a nested value to be deserialized
        // as an application object, or cause the client to fetch the entire entry.
        var nested = Processors.Fragment(city, Extractors.Property<object?, int>("nested"));
        try
        {
            await cache.InvokeAsync("item", nested, token);
            throw new InvalidDataException("A non-scalar fragment value was accepted.");
        }
        catch (NotSupportedException)
        {
            // Only plain POF scalar fields can be materialized.
        }
    }
}
