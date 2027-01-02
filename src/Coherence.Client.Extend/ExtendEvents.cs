/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Events;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging.Impl;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Tangosol.Util.Filter;

namespace Oracle.Coherence.Client.Extend;

internal sealed partial class ExtendCache : ICacheEventTransport
{
    public async Task<IAsyncDisposable> ListenAsync(CacheListener listener, CancellationToken token)
    {
        var endpoint = await AcquireAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var registration = new Registration(endpoint, listener);
        // Install the sink first. An event may arrive before the add acknowledgement.
        endpoint.Cache.EventObserver = registration;
        await registration.ChangeAsync(true).ConfigureAwait(false);
        return registration;
    }

    // Never reacquire a channel to remove a listener from an older generation.
    private sealed partial class Registration(Endpoint endpoint, CacheListener listener) :
        RemoteNamedCache.IEventObserver, IAsyncDisposable
    {
        private readonly Func<object?, object?> _decode = endpoint.Cache.FromBinaryConverter.Convert;

        internal async Task ChangeAsync(bool add)
        {
            try
            {
                var request = (ListenerFilterRequest)endpoint.Channel.MessageFactory
                    .CreateMessage(ListenerFilterRequest.TYPE_ID);
                request.Filter = AlwaysFilter.Instance;
                request.FilterId = listener.Id;
                request.Add = add;
                await SendAsync(endpoint, request, false, listener.Shutdown).ConfigureAwait(false);
            }
            catch
            {
                // No acknowledgement means the remote registration is uncertain.
                // Retire only this cache's private channel, never the shared service.
                await Task.Run(endpoint.Channel.Close).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }

        public void OnEvent(CacheEvent entry)
        {
            if (entry.IsTruncate)
            {
                listener.Stop(new IOException("The cache was truncated."));
            }
            else if (!entry.IsPriming && (entry.FilterIds?.Contains(listener.Id) == true || entry.FilterId == listener.Id))
            {
                listener.Publish(new((CacheEventKind)entry.EventType, entry.Key,
                    entry.ValueOld, entry.ValueNew, entry.IsSynthetic, entry.IsExpired, _decode));
            }
        }

        public void OnClosed() => listener.Stop(new IOException("The Extend cache channel closed."));

        public async ValueTask DisposeAsync()
        {
            // A close can wake subscribers before the channel clears IsOpen.
            if (!listener.Shutdown.IsCancellationRequested && endpoint.Channel is Channel { IsOpen: true, Closing: null })
            {
                await ChangeAsync(false).ConfigureAwait(false);
            }
            if (ReferenceEquals(endpoint.Cache.EventObserver, this))
            {
                endpoint.Cache.EventObserver = null;
            }
        }
    }
}
