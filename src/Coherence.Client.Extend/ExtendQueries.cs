/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;
using System.Runtime.CompilerServices;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Net.Partition;
using Tangosol.Util;
using Tangosol.Util.Filter;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendCache : IQueryTransport
{
    bool IQueryTransport.IsConnectionFailure(Exception error) =>
        error is Tangosol.Net.Messaging.ConnectionException or System.Net.Sockets.SocketException or IOException;

    public async Task<List<KeyValuePair<TKey, TValue>>> QueryAsync<TKey, TValue>(
        FilterDefinition filter, int limit, CancellationToken token) where TKey : notnull
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var predicate = CreateQueryFilter(filter, limit);
        var response = await QueryBatchAsync(endpoint, predicate, null, token).ConfigureAwait(false);
        if (response.Cookie != null)
        {
            throw new InvalidDataException("Expected one complete LimitFilter result.");
        }
        return ReadEntries<TKey, TValue>(endpoint, response, limit, token);
    }

    public async IAsyncEnumerable<List<KeyValuePair<TKey, TValue>>> ScanAsync<TKey, TValue>(
        int maxTransferRows, [EnumeratorCancellation] CancellationToken token) where TKey : notnull
    {
        // Never carry a cookie to a replacement channel on reconnect.
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        Binary? cookie = null;
        do
        {
            var response = await QueryBatchAsync(endpoint, AlwaysFilter.Instance, cookie, token).ConfigureAwait(false);
            if (cookie != null && cookie.Equals(response.Cookie))
            {
                throw new InvalidDataException("The Extend scan cookie did not advance.");
            }
            cookie = response.Cookie;
            yield return ReadEntries<TKey, TValue>(endpoint, response, maxTransferRows, token);
        }
        while (cookie != null);
    }

    private static IFilter CreateQueryFilter(FilterDefinition filter, int? limit = null)
    {
        var selection = filter as PartitionSelection;
        IFilter predicate = CacheQueries.Create(selection?.Inner ?? filter);
        if (limit is int count)
        {
            predicate = new LimitFilter(predicate, count);
        }
        if (selection == null)
        {
            return predicate;
        }

        // Java's ViewMap checks the partition mask before looking for a LimitFilter.
        var partitions = new PartitionSet(selection.Count);
        foreach (int id in selection.Selected)
        {
            partitions.Add(id);
        }
        return new PartitionedFilter(predicate, partitions);
    }

    private static async Task<NamedCachePartialResponse> QueryBatchAsync(
        Endpoint endpoint, IFilter filter, Binary? cookie, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = (QueryRequest)endpoint.Channel.MessageFactory.CreateMessage(QueryRequest.TYPE_ID);
        request.Filter = filter;
        request.Cookie = cookie;
        request.KeysOnly = false;
        var status = (Request.RequestStatus)endpoint.Channel.Send(request);
        var response = await status.WaitForResponseAsync(token).ConfigureAwait(false);
        return response as NamedCachePartialResponse
            ?? throw new InvalidDataException("Unexpected Extend query response.");
    }

    private static List<KeyValuePair<TKey, TValue>> ReadEntries<TKey, TValue>(Endpoint endpoint,
        NamedCachePartialResponse response, int limit, CancellationToken token) where TKey : notnull
    {
        if (response.Result is not ICollection entries || entries.Count > limit)
        {
            throw new InvalidDataException("Invalid or oversized Extend query response.");
        }
        var rows = new QueryRows<TKey, TValue>(limit);
        var converter = endpoint.Cache.FromBinaryConverter;
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (item is not DictionaryEntry { Key: Binary key } entry)
            {
                throw new InvalidDataException("Invalid Extend query entry.");
            }
            rows.Add(converter.Convert(Undecorate(key)), converter.Convert(entry.Value));
        }
        return rows.Entries;
    }

    public async Task<object?> AggregateAsync(AggregateKind kind, FilterDefinition filter, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var request = (AggregateFilterRequest)endpoint.Channel.MessageFactory.CreateMessage(AggregateFilterRequest.TYPE_ID);
        request.Aggregator = CacheAggregators.Create(kind);
        request.Filter = CreateQueryFilter(filter);
        var result = await SendAsync(endpoint, request, false, token).ConfigureAwait(false);
        return result is Binary ? endpoint.Cache.FromBinaryConverter.Convert(result) : result;
    }

    public async Task IndexAsync(Projection projection, bool add, bool ordered, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var request = (IndexRequest)endpoint.Channel.MessageFactory.CreateMessage(IndexRequest.TYPE_ID);
        request.Extractor = CacheQueries.Extract(projection);
        request.Add = add;
        request.IsOrdered = ordered;
        await SendAsync(endpoint, request, true, token).ConfigureAwait(false);
    }
}
