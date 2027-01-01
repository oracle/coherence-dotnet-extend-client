/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Events;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.CacheService;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendCache
{
    private sealed partial class Registration : IPrimingRegistration
    {
        public async Task<PrimingReply> PrimeAsync(object key, CancellationToken token)
        {
            var request = (ListenerKeyRequest)endpoint.Channel.MessageFactory.CreateMessage(ListenerKeyRequest.TYPE_ID);
            if (request.ImplVersion < 7)
            {
                // v6 accepts a request but cannot identify the priming reply.
                throw new NotSupportedException("Key priming requires NamedCache protocol version 7 or later.");
            }
            if (endpoint.Cache.CacheService is not RemoteCacheService { Channel: { IsOpen: true } service } ||
                !ReferenceEquals(service.Connection, endpoint.Channel.Connection))
            {
                throw new IOException("The Extend listener no longer has a matching cache service.");
            }

            var binary = (Binary)endpoint.Cache.KeyToBinaryConverter.Convert(key);
            var selected = Undecorate(binary);
            var signal = new PrimingSignal(raw => raw is Binary actual && selected.Equals(Undecorate(actual)));
            request.Key = binary;
            request.Add = true;
            request.IsPriming = true;

            // Java's MapListenerProxy omits old values for every update to a priming key.
            // Open a private cache channel on this generation, outside the shared cache store.
            var ensure = (EnsureCacheRequest)service.MessageFactory.CreateMessage(EnsureCacheRequest.TYPE_ID);
            ensure.CacheName = endpoint.Cache.CacheName;
            token.ThrowIfCancellationRequested();
            var address = await SendAsync(endpoint, ensure, false, listener.Shutdown, service).ConfigureAwait(false);
            if (address is not string location || !Uri.TryCreate(location, UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException("The Extend proxy returned an invalid priming channel address.");
            }
            var cache = new RemoteNamedCache
            {
                CacheName = endpoint.Cache.CacheName,
                CacheService = endpoint.Cache.CacheService,
                EventDispatcher = endpoint.Cache.EventDispatcher,
                EventObserver = new PrimingObserver(signal, _decode)
            };
            // EnsureCache has reserved a channel. Accept it even on cancellation so the
            // finally block below can release it before abandoning the priming request.
            var channel = await Task.Run(() => service.Connection.AcceptChannel(
                uri, cache, endpoint.Channel.Principal), CancellationToken.None).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var status = (Request.RequestStatus)channel.Send(request);
                await status.WaitForResponseAsync(token).ConfigureAwait(false);
                var timeout = status.DefaultTimeoutMillis is > 0 and <= int.MaxValue
                    ? TimeSpan.FromMilliseconds(status.DefaultTimeoutMillis) : TimeSpan.FromSeconds(15);
                return await signal.WaitAsync(timeout, token).ConfigureAwait(false);
            }
            finally
            {
                // Even if the add acknowledgement is lost, nothing can reuse this channel.
                await Task.Run(channel.Close, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private sealed class PrimingObserver(PrimingSignal signal, Func<object?, object?> decode)
        : RemoteNamedCache.IEventObserver
    {
        public void OnEvent(CacheEvent entry)
        {
            if (entry.IsTruncate)
            {
                signal.Stop();
            }
            else if (entry.IsPriming)
            {
                signal.Receive(new((CacheEventKind)entry.EventType, entry.Key, entry.ValueOld,
                    entry.ValueNew is Binary { Length: 0 } ? null : entry.ValueNew,
                    entry.IsSynthetic, entry.IsExpired, decode),
                    entry.FilterId > 0 || entry.FilterIds?.Any(id => id > 0) == true);
            }
        }

        public void OnClosed() => signal.Stop();
    }
}
