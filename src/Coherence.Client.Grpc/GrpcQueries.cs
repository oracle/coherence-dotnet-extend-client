/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Runtime.CompilerServices;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Tangosol.Util;
using Tangosol.Util.Filter;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcCache : IQueryTransport
{
    public async Task<List<KeyValuePair<TKey, TValue>>> QueryAsync<TKey, TValue>(
        FilterDefinition filter, int limit, CancellationToken token) where TKey : notnull
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        var payload = new QueryRequest { Filter = Encode(new LimitFilter(CacheQueries.Create(filter), limit)) };
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.QueryEntries, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        var replies = await binding.Connection.RequestBatchAsync(request, limit, token).ConfigureAwait(false);
        return ReadEntries<TKey, TValue>(replies, 0, binding.Id, limit, token);
    }

    public async IAsyncEnumerable<List<KeyValuePair<TKey, TValue>>> ScanAsync<TKey, TValue>(
        int maxTransferRows, [EnumeratorCancellation] CancellationToken token) where TKey : notnull
    {
        // Pin both the stream and the cache ID for this enumeration.
        var binding = await BindAsync(token).ConfigureAwait(false);
        var cookie = ByteString.Empty;
        do
        {
            token.ThrowIfCancellationRequested();
            if (binding.Connection.WasDestroyed(binding.Id))
            {
                throw new InvalidOperationException("The cache was destroyed during the scan.");
            }
            var request = new NamedCacheRequest
            {
                Type = NamedCacheRequestType.PageOfEntries, CacheId = binding.Id,
                Message = Any.Pack(new BytesValue { Value = cookie })
            };
            // PageOfEntries returns the next cookie first, then zero or more rows.
            var replies = await binding.Connection.RequestBatchAsync(request, maxTransferRows + 1, token)
                .ConfigureAwait(false);
            if (replies.Count == 0)
            {
                throw new InvalidDataException("Missing gRPC scan cookie.");
            }
            var next = Payload(replies[0], binding.Id).Unpack<BytesValue>().Value;
            if (!next.IsEmpty && next == cookie)
            {
                throw new InvalidDataException("The gRPC scan cookie did not advance.");
            }
            cookie = next;
            yield return ReadEntries<TKey, TValue>(replies, 1, binding.Id, maxTransferRows, token);
        }
        while (!cookie.IsEmpty);
    }

    private List<KeyValuePair<TKey, TValue>> ReadEntries<TKey, TValue>(IReadOnlyList<ProxyResponse> replies,
        int start, int id, int limit, CancellationToken token) where TKey : notnull
    {
        var rows = new QueryRows<TKey, TValue>(limit);
        for (int i = start; i < replies.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = Payload(replies[i], id).Unpack<BinaryKeyAndValue>();
            rows.Add(Decode(entry.Key), Decode(entry.Value));
        }
        return rows.Entries;
    }

    private static Any Payload(ProxyResponse reply, int id)
    {
        var response = reply.Message.Unpack<NamedCacheResponse>();
        if (response.Type != ResponseType.Message || response.CacheId != id || response.Message == null)
        {
            throw new InvalidDataException("Unexpected query response type or cache ID.");
        }
        return response.Message;
    }

    public async Task<object?> AggregateAsync(AggregateKind kind, FilterDefinition filter, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var payload = new ExecuteRequest
        {
            Agent = Encode(CacheAggregators.Create(kind)),
            Keys = new KeysOrFilter { Filter = Encode(CacheQueries.Create(filter)) }
        };
        var response = await SendAsync(NamedCacheRequestType.Aggregate, payload, token).ConfigureAwait(false);
        return Decode(response.Message.Unpack<BytesValue>().Value);
    }

    public async Task IndexAsync(Projection projection, bool add, bool ordered, CancellationToken token)
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        var payload = new IndexRequest { Extractor = Encode(CacheQueries.Extract(projection)), Add = add, Sorted = ordered };
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.Index, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        await binding.Connection.RequestBatchAsync(request, 0, token, name).ConfigureAwait(false);
    }

    private object? Decode(ByteString bytes) =>
        bytes.IsEmpty ? null : SerializationHelper.FromBinary(new Binary(bytes.ToByteArray()), context);
}
