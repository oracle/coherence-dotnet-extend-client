/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;

namespace Oracle.Coherence.Client.Extend;

internal sealed class ExtendCache(RemoteNamedCache cache, Action release) : ICacheTransport
{
    // Keep the channel and its converters together for the lifetime of this handle.
    private readonly IChannel _channel = cache.Channel;

    public async Task<CacheValue<object?>> GetAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = (GetAllRequest)_channel.MessageFactory.CreateMessage(GetAllRequest.TYPE_ID);
        request.Keys = new[] { cache.KeyToBinaryConverter.Convert(key) };

        // A singleton GetAll reports presence even when the stored value is null.
        // Inspect the single value directly since the returned key may be undecorated.
        var result = (IDictionary?)await SendAsync(request, false, token).ConfigureAwait(false);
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

    public Task PutAsync(object key, object? value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = (PutRequest)_channel.MessageFactory.CreateMessage(PutRequest.TYPE_ID);
        request.Key = cache.KeyToBinaryConverter.Convert(key);
        request.Value = cache.ValueToBinaryConverter.Convert(value);
        request.IsReturnRequired = false;
        return SendAsync(request, true, token);
    }

    public Task RemoveAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = (RemoveRequest)_channel.MessageFactory.CreateMessage(RemoveRequest.TYPE_ID);
        request.Key = cache.KeyToBinaryConverter.Convert(key);
        request.IsReturnRequired = false;
        return SendAsync(request, true, token);
    }

    private async Task<object?> SendAsync(IRequest request, bool mutation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var status = (Request.RequestStatus)_channel.Send(request);
            var response = await status.WaitForResponseAsync(token).ConfigureAwait(false);
            return response.Result;
        }
        catch (Exception e) when (mutation && request.Status is Request.RequestStatus
            { DispatchStarted: true, HasFailureResponse: false })
        {
            // A send can fail partway through. Never retry a mutation.
            throw new UncertainMutationException(cache.CacheName, e);
        }
    }

    public ValueTask DisposeAsync() => new(Task.Run(release));
}
