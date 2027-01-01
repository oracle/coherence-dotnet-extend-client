/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;

namespace ProviderConsumer;

/// <summary>One application method compiled even in the API-only consumer.</summary>
internal static class Stock
{
    /// <summary>Observe an update made through another provider and read it back on the same handle.</summary>
    internal static async Task VerifyAsync(ICoherenceSession writer, ICoherenceSession reader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string name = $"stock-{Guid.NewGuid():N}";
        const string item = "part-17";
        await using var stock = await writer.GetCacheAsync<string, long>(name, token);
        await using var view = await reader.GetCacheAsync<string, long>(name, token);
        await stock.PutAsync(item, 40L, token);
        try
        {
            await using var changes = await view.SubscribeAsync(cancellationToken: token);
            await using var events = changes.ReadAllAsync(token).GetAsyncEnumerator();
            var updated = await stock.InvokeAsync(item, Processors.Increment(2), token);
            if (updated != new CacheValue<long>(true, 42L) || !await events.MoveNextAsync() ||
                events.Current.Kind != CacheEventKind.Updated || events.Current.Key != item ||
                events.Current.OldValue != new CacheValue<long>(true, 40L) || events.Current.NewValue != updated)
            {
                throw new InvalidDataException("The update and its entry event disagree.");
            }

            var filter = Extractors.Identity<long>().AtLeast(42L);
            var row = (await view.QueryAsync(filter, 1, token)).Single();
            var total = await view.AggregateAsync(Aggregations.LongSum(), filter, token);
            if (row.Key != item || row.Value != updated.Value || total != updated.Value)
            {
                throw new InvalidDataException("The updated row and the aggregate disagree.");
            }
        }
        finally
        {
            await stock.RemoveAsync(item, token);
        }
    }
}
