/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Client.Grpc.Protocol;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcCache : ICacheEventTransport
{
    public async Task<IAsyncDisposable> ListenAsync(CacheListener listener, CancellationToken token)
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        var filter = Control(CacheControls.Always());
        token.ThrowIfCancellationRequested();
        return await binding.Connection.AddListenerAsync(binding.Id, listener, filter, this).ConfigureAwait(false);
    }

    internal object? Decode(object? raw) => raw is ByteString { IsEmpty: false } bytes
        ? Decode(bytes) : null;
}

internal sealed partial class GrpcConnection
{
    // Cache IDs are local to this stream. A release can reuse the same ID, so
    // also match the filter ID before forwarding an event to a new listener.
    private interface IMapObserver
    {
        void Stop(Exception reason);
        void Publish(MapEventMessage entry);
    }

    private readonly Dictionary<int, IMapObserver> _listeners = new();

    internal async Task<IAsyncDisposable> AddListenerAsync(int id, CacheListener listener, ByteString filter,
        GrpcCache cache)
    {
        var registration = new Registration(this, id, listener, filter, cache);
        lock (_gate)
        {
            if (_failure != null || _destroyed.Contains(id))
            {
                throw new IOException("The gRPC cache binding closed before registration.", _failure);
            }
            _listeners.Add(id, registration);
        }
        try
        {
            await registration.ChangeAsync(true).ConfigureAwait(false);
            return registration;
        }
        catch
        {
            lock (_gate)
            {
                _listeners.Remove(id);
            }
            throw;
        }
    }

    private void ReceiveEvent(NamedCacheResponse response)
    {
        IMapObserver? registration;
        lock (_gate)
        {
            if (response.Type == ResponseType.Destroyed)
            {
                _destroyed.Add(response.CacheId);
            }
            _listeners.TryGetValue(response.CacheId, out registration);
        }
        if (registration != null)
        {
            switch (response.Type)
            {
                case ResponseType.Destroyed:
                    registration.Stop(new IOException("The cache was destroyed."));
                    break;
                case ResponseType.Truncated:
                    registration.Stop(new IOException("The cache was truncated."));
                    break;
                case ResponseType.MapEvent:
                    registration.Publish(response.Message.Unpack<MapEventMessage>());
                    break;
            }
        }
    }

    // Called under _gate. No network calls or user callbacks here.
    private void StopListeners(Exception reason)
    {
        foreach (var registration in _listeners.Values)
        {
            registration.Stop(new IOException("The gRPC event stream closed.", reason));
        }
        _listeners.Clear();
    }

    private sealed class Registration(GrpcConnection owner, int cacheId, CacheListener listener,
        ByteString filter, GrpcCache cache) : IAsyncDisposable, IMapObserver, IPrimingRegistration
    {
        public Task<PrimingReply> PrimeAsync(object key, CancellationToken token) =>
            cache.PrimeAsync(owner, cacheId, key, token);

        public void Stop(Exception reason) => listener.Stop(reason);

        public void Publish(MapEventMessage entry)
        {
            if (!entry.Priming && !entry.VersionUpdate && entry.FilterIds.Contains(listener.Id))
            {
                listener.Publish(new((CacheEventKind)entry.Id, entry.Key, entry.OldValue, entry.NewValue,
                    entry.Synthetic, entry.Expired, cache.Decode));
            }
        }

        internal async Task ChangeAsync(bool subscribe)
        {
            var request = new NamedCacheRequest
            {
                Type = NamedCacheRequestType.MapListener,
                CacheId = cacheId,
                Message = Any.Pack(new MapListenerRequest
                {
                    Subscribe = subscribe, FilterId = listener.Id, KeyOrFilter = new KeyOrFilter { Filter = filter }
                })
            };
            try
            {
                await owner.RequestBatchAsync(request, 0, listener.Shutdown).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or InvalidDataException)
            {
                // A missing or malformed acknowledgement leaves the remote filter's
                // membership unknown. Only closing the stream retires that registration.
                owner.Stop(error);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                if (!owner._listeners.Remove(cacheId) || owner._destroyed.Contains(cacheId))
                {
                    return;
                }
            }
            if (!listener.Shutdown.IsCancellationRequested)
            {
                await ChangeAsync(false).ConfigureAwait(false);
            }
        }
    }
}
