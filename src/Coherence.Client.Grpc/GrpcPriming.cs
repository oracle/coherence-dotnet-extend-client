/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Grpc.Protocol;

namespace Oracle.Coherence.Client.Grpc;

internal sealed partial class GrpcCache
{
    internal async Task<PrimingReply> PrimeAsync(GrpcConnection owner, int cacheId, object key,
        CancellationToken token)
    {
        var binding = Volatile.Read(ref _binding);
        if (binding.Connection != owner || binding.Id != cacheId || !owner.IsOpen || owner.WasDestroyed(cacheId))
        {
            throw new IOException("The gRPC listener no longer has a matching cache binding.");
        }
        var encoded = Encode(key);
        // A separate EnsureCache on the main stream would leave a server proxy until
        // session shutdown. A temporary stream isolates the key and any missing ACK.
        await using var connection = await session.OpenPrimingAsync(token).ConfigureAwait(false);
        int id = await connection.EnsureAsync(name, token).ConfigureAwait(false);
        return await connection.PrimeAsync(id, encoded, Decode, token).ConfigureAwait(false);
    }
}

internal sealed partial class GrpcConnection
{
    internal async Task<PrimingReply> PrimeAsync(int id, ByteString key, Func<object?, object?> decode,
        CancellationToken token)
    {
        var signal = new PrimingSignal(raw => raw is ByteString actual && key.Equals(actual));
        lock (_gate)
        {
            if (_failure != null || _destroyed.Contains(id))
            {
                throw new IOException("The gRPC priming stream closed before registration.", _failure);
            }
            _listeners.Add(id, new PrimingObserver(signal, decode));
        }

        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.MapListener,
            CacheId = id,
            Message = Any.Pack(new MapListenerRequest
            {
                Subscribe = true, Priming = true, KeyOrFilter = new KeyOrFilter { Key = key }
            })
        };
        await RequestBatchAsync(request, 0, token).ConfigureAwait(false);
        return await signal.WaitAsync(_timeout, token).ConfigureAwait(false);
    }

    private sealed class PrimingObserver(PrimingSignal signal, Func<object?, object?> decode) : IMapObserver
    {
        public void Stop(Exception reason) => signal.Stop();

        public void Publish(MapEventMessage entry)
        {
            if (entry.Priming && !entry.VersionUpdate)
            {
                signal.Receive(new((CacheEventKind)entry.Id, entry.Key, null,
                    entry.NewValue.IsEmpty ? null : entry.NewValue, entry.Synthetic, entry.Expired, decode),
                    entry.FilterIds.Any(id => id > 0));
            }
        }
    }
}
