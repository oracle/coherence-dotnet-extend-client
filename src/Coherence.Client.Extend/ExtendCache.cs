/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Processing;
using Tangosol.Net.Cache;
using Tangosol.IO.Pof;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.CacheService;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util;
using Tangosol.Util.Filter;
using Operation = Tangosol.Net.Messaging.Impl.NamedCache.ContinuousAggregationRequest.OperationCode;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendCache(RemoteNamedCache initial, Func<RemoteNamedCache> reconnect, Action release)
    : ProcessorDispatch<IEntryProcessor>, ICacheTransport, IProcessorTransport
{
    private readonly Lock _gate = new();
    private Task<Endpoint> _endpoint = Task.FromResult(new Endpoint(initial));
    private bool _closed;

    // Read under _gate. A reconnect that is pending or failed has no usable channel.
    private IChannel? CurrentChannel => _endpoint.IsCompletedSuccessfully ? _endpoint.Result.Channel : null;

    // Only a new operation may reconnect. Each request uses the same snapshot
    // for conversion, dispatch and completion, even if its channel later dies.
    private Task<Endpoint> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_endpoint.IsCompleted)
            {
                var current = CurrentChannel;
                if (current is Channel { ClosedByPeer: true })
                {
                    throw new InvalidOperationException("The cache was destroyed. Release this handle before reacquiring it.");
                }
                var closing = (current as Channel)?.Closing;
                if (closing != null || current?.IsOpen != true)
                {
                    _endpoint = ReconnectAsync(closing);
                }
            }
            return _endpoint.WaitAsync(token);
        }
    }

    private async Task<Endpoint> ReconnectAsync(Task? closing)
    {
        // Close cancels outstanding requests before marking the connection closed.
        // Each caller cancels its own wait, never the shared handoff.
        if (closing != null)
        {
            await closing.ConfigureAwait(false);
        }
        return await Task.Run(() => new Endpoint(reconnect())).ConfigureAwait(false);
    }

    private sealed class Endpoint(RemoteNamedCache cache)
    {
        internal RemoteNamedCache Cache { get; } = cache;
        internal IChannel Channel { get; } = cache.Channel
            ?? throw new ConnectionException("The Extend channel closed during acquisition.");
    }

    public bool? IsDestroyed
    {
        get
        {
            lock (_gate)
            {
                var current = CurrentChannel;
                // NamedCacheProxy closes just this channel when the cache is destroyed.
                if (current is Channel { ClosedByPeer: true })
                {
                    return true;
                }
                return !_closed && current is Channel { IsOpen: true, Closing: null } ? false : null;
            }
        }
    }

    public async Task ClearAsync(bool truncate, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var request = (ClearRequest)endpoint.Channel.MessageFactory.CreateMessage(ClearRequest.TYPE_ID);
        if (truncate && request.ImplVersion <= 5)
        {
            throw new NotSupportedException("Truncate requires NamedCache protocol version 6 or later.");
        }
        request.IsTruncate = truncate;
        await SendAsync(endpoint, request, true, token).ConfigureAwait(false);
    }

    public async Task DestroyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Endpoint endpoint;
        IChannel service;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            // The destroy request belongs to CacheService, not NamedCache.
            // Never re-ensure by name or follow a replacement connection.
            if (CurrentChannel is not Channel { IsOpen: true, Closing: null, ClosedByPeer: false } channel ||
                _endpoint.Result.Cache.CacheService is not RemoteCacheService { Channel: { IsOpen: true } current } ||
                !ReferenceEquals(current.Connection, channel.Connection))
            {
                throw new InvalidOperationException("Destroy requires a live cache and matching cache service.");
            }
            endpoint = _endpoint.Result;
            service = current;
        }
        var request = (DestroyCacheRequest)service.MessageFactory.CreateMessage(DestroyCacheRequest.TYPE_ID);
        request.CacheName = endpoint.Cache.CacheName;
        await SendAsync(endpoint, request, true, token, service).ConfigureAwait(false);
    }

    public async Task<bool> IsReadyAsync(CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        // The factory belongs to this channel. Re-evaluate its version after reconnect.
        var request = (ReadyRequest)endpoint.Channel.MessageFactory.CreateMessage(ReadyRequest.TYPE_ID);
        var result = await SendAsync(endpoint, request, false, token).ConfigureAwait(false);
        return result is bool ready ? ready : throw new InvalidDataException("Expected a Boolean readiness response.");
    }

    public async Task<object?> ContinuousAggregationAsync(
        AggregateKind kind, AggregateAction action, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var request = (ContinuousAggregationRequest)endpoint.Channel.MessageFactory
            .CreateMessage(ContinuousAggregationRequest.TYPE_ID);
        request.Filter = AlwaysFilter.Instance;
        request.Aggregator = CacheAggregators.Create(kind);
        request.Operation = action switch
        {
            AggregateAction.Register => Operation.Register,
            AggregateAction.Query => Operation.Query,
            AggregateAction.Remove => Operation.Remove,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        try
        {
            var result = await SendAsync(endpoint, request, action != AggregateAction.Query, token)
                .ConfigureAwait(false);
            return result is Binary ? endpoint.Cache.FromBinaryConverter.Convert(result) : result;
        }
        catch (PortableException error) when (UnsupportedService(error))
        {
            // Only the service can inspect the capabilities of its current storage owners.
            throw new NotSupportedException("The cache service does not support continuous aggregation.", error);
        }
    }

    private static bool UnsupportedService(PortableException error)
    {
        for (var cause = error; cause != null; cause = cause.InnerException as PortableException)
        {
            if (cause.Name == "Portable(java.lang.UnsupportedOperationException)")
            {
                return true;
            }
        }
        return false;
    }

    public async Task<CacheValue<object?>> GetAsync(object key, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var cache = endpoint.Cache;
        var request = (GetAllRequest)endpoint.Channel.MessageFactory.CreateMessage(GetAllRequest.TYPE_ID);
        request.Keys = new[] { cache.KeyToBinaryConverter.Convert(key) };

        // A singleton GetAll reports presence even when the stored value is null.
        // Inspect the single value directly since the returned key may be undecorated.
        var result = (IDictionary?)await SendAsync(endpoint, request, false, token).ConfigureAwait(false);
        if (result is null || result.Count == 0)
        {
            return default;
        }
        if (result.Count != 1)
        {
            throw new InvalidDataException("Received multiple entries for a single-key read.");
        }

        var value = result.Values.Cast<object?>().Single();
        return new(true, cache.FromBinaryConverter.Convert(value));
    }

    public async Task<IReadOnlyDictionary<TKey, object?>> GetAllAsync<TKey>(
        IReadOnlyCollection<TKey> keys, CancellationToken token) where TKey : notnull
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var cache = endpoint.Cache;
        var request = (GetAllRequest)endpoint.Channel.MessageFactory.CreateMessage(GetAllRequest.TYPE_ID);
        var encoded = new List<Binary>(keys.Count);
        var requested = new Dictionary<Binary, TKey>(keys.Count);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            var binary = (Binary)cache.KeyToBinaryConverter.Convert(key);
            if (requested.TryAdd(Undecorate(binary), key))
            {
                encoded.Add(binary);
            }
        }
        request.Keys = encoded;
        var result = (IDictionary?)await SendAsync(endpoint, request, false, token).ConfigureAwait(false);
        var entries = new Dictionary<TKey, object?>();
        if (result != null)
        {
            foreach (DictionaryEntry entry in result)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Key is not Binary binary || !requested.Remove(Undecorate(binary), out var key))
                {
                    throw new InvalidDataException("Unexpected or duplicate key in GetAll response.");
                }
                entries.Add(key, cache.FromBinaryConverter.Convert(entry.Value));
            }
        }
        return entries;
    }

    // Integer decorations route associated keys. The proxy may omit them on return.
    private static Binary Undecorate(Binary key) => SerializationHelper.IsIntDecorated(key)
        ? SerializationHelper.RemoveIntDecoration(key) : key;

    public async Task PutAllAsync<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> entries, CancellationToken token)
        where TKey : notnull
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var cache = endpoint.Cache;
        var request = (PutAllRequest)endpoint.Channel.MessageFactory.CreateMessage(PutAllRequest.TYPE_ID);
        var map = new Hashtable(entries.Count);
        foreach (var (key, value) in entries)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(key);
            map.Add(cache.KeyToBinaryConverter.Convert(key), cache.ValueToBinaryConverter.Convert(value));
        }
        request.Map = map;
        await SendAsync(endpoint, request, true, token).ConfigureAwait(false);
    }

    public async Task PutAsync(object key, object? value, long expiryMillis, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var cache = endpoint.Cache;
        var request = (PutRequest)endpoint.Channel.MessageFactory.CreateMessage(PutRequest.TYPE_ID);
        request.Key = cache.KeyToBinaryConverter.Convert(key);
        request.Value = cache.ValueToBinaryConverter.Convert(value);
        request.ExpiryDelay = expiryMillis;
        request.IsReturnRequired = false;
        await SendAsync(endpoint, request, true, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<TKey, TResult>> InvokeAllAsync<TKey, TResult>(IReadOnlyCollection<TKey> keys,
        ProcessorDefinition definition, CancellationToken token) where TKey : notnull
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var batch = new ProcessorBatch<Binary, TKey, TResult>(keys,
            key => (Binary)endpoint.Cache.KeyToBinaryConverter.Convert(key), token, Undecorate);
        var request = (InvokeAllRequest)endpoint.Channel.MessageFactory.CreateMessage(InvokeAllRequest.TYPE_ID);
        request.Keys = batch.Keys;
        request.Processor = CacheProcessors.CreateBatch(definition);
        token.ThrowIfCancellationRequested();
        try
        {
            var status = (Request.RequestStatus)endpoint.Channel.Send(request);
            var response = await status.WaitForResponseAsync(token).ConfigureAwait(false);
            if (response.Result is not IDictionary entries || entries.Count != batch.Keys.Count)
            {
                throw new InvalidDataException("Expected one processor result per requested key.");
            }
            var decoder = definition.Decoder;
            foreach (DictionaryEntry entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Key is not Binary key)
                {
                    throw new InvalidDataException("Invalid processor result key.");
                }
                batch.Receive(key, DecodeProcessor(endpoint, entry.Value, decoder, batch: true));
            }
            return batch.Complete();
        }
        catch (Exception error) when (definition.Mutates &&
            request.Status is Request.RequestStatus { DispatchStarted: true })
        {
            // Even a server error can follow successful changes to other keys.
            throw new UncertainMutationException(endpoint.Cache.CacheName, error);
        }
    }

    protected override IEntryProcessor CreateMutation(CacheValue<object?> expected, CacheValue<object?> replacement) =>
        ConditionalMutation.Create(expected, replacement);

    protected override IEntryProcessor CreateProcessor(ProcessorDefinition definition) => CacheProcessors.Create(definition);

    protected override async Task<TResult> InvokeCoreAsync<TResult>(object key, IEntryProcessor processor, bool mutation,
        Func<object?, TResult> read, ProcessorDecoder? decoder, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var request = (InvokeRequest)endpoint.Channel.MessageFactory.CreateMessage(InvokeRequest.TYPE_ID);
        request.Key = endpoint.Cache.KeyToBinaryConverter.Convert(key);
        request.Processor = processor;
        var result = await SendAsync(endpoint, request, mutation, token).ConfigureAwait(false);
        try
        {
            return read(DecodeProcessor(endpoint, result, decoder, batch: false));
        }
        catch (Exception error) when (mutation)
        {
            throw new UncertainMutationException(endpoint.Cache.CacheName, error);
        }
    }

    private static object? DecodeProcessor(Endpoint endpoint, object? result, ProcessorDecoder? decoder, bool batch)
    {
        if (decoder == null)
        {
            return endpoint.Cache.FromBinaryConverter.Convert(result);
        }
        return result switch
        {
            null when !batch => null,
            Binary binary => decoder(binary.ToByteArray(), batch),
            _ => throw new InvalidDataException("Expected a processor result in Coherence binary format.")
        };
    }

    public async Task RemoveAsync(object key, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        var cache = endpoint.Cache;
        var request = (RemoveRequest)endpoint.Channel.MessageFactory.CreateMessage(RemoveRequest.TYPE_ID);
        request.Key = cache.KeyToBinaryConverter.Convert(key);
        request.IsReturnRequired = false;
        await SendAsync(endpoint, request, true, token).ConfigureAwait(false);
    }

    private static async Task<object?> SendAsync(Endpoint endpoint, IRequest request, bool mutation,
        CancellationToken token, IChannel? service = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var status = (Request.RequestStatus)(service ?? endpoint.Channel).Send(request);
            var response = await status.WaitForResponseAsync(token).ConfigureAwait(false);
            return response.Result;
        }
        catch (Exception e) when (mutation && request.Status is Request.RequestStatus
            { DispatchStarted: true, HasFailureResponse: false })
        {
            // A send can fail partway through. Never retry a mutation.
            throw new UncertainMutationException(endpoint.Cache.CacheName, e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<Endpoint> pending;
        lock (_gate)
        {
            _closed = true;
            pending = _endpoint;
        }
        // Observe a failed reconnect without throwing it again on release.
        await ((Task) pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Run(release).ConfigureAwait(false);
    }
}
