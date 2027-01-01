/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client;

namespace GrpcInterop;

/// <summary>Check cluster-wide mutations against a live peer on the other transport.</summary>
internal static class CacheMaintenance
{
    internal static async Task VerifyAsync(ICoherenceSession writer, ICoherenceSession reader)
    {
        string name = $"grpc-lifecycle-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var owner = await writer.GetCacheAsync<string, string>(name, token);
        var peer = await reader.GetCacheAsync<string, string>(name, token);
        if (!await owner.IsReadyAsync(token) || !await peer.IsReadyAsync(token))
        {
            throw new InvalidDataException("A cache was not ready.");
        }

        await peer.PutAsync("key", "initial", token);
        await owner.ClearAsync(token);
        if ((await peer.GetAsync("key", token)).Found)
        {
            throw new InvalidDataException("Clear left a mapping behind.");
        }
        await peer.PutAsync("key", "second", token);
        await owner.TruncateAsync(token);
        if ((await peer.GetAsync("key", token)).Found || peer.IsDestroyed != false)
        {
            throw new InvalidDataException("Truncate must leave an empty, usable cache.");
        }
        await peer.PutAsync("key", "last", token);
        await owner.DestroyAsync(token);
        if (owner.IsDestroyed != true || owner.IsReleased)
        {
            throw new InvalidDataException("Destroy must invalidate the original handle until release.");
        }
        while (peer.IsDestroyed != true)
        {
            await Task.Delay(20, token);
        }
        await peer.ReleaseAsync(token);
        await owner.ReleaseAsync(token);
        var replacement = await writer.GetCacheAsync<string, string>(name, token);
        if ((await replacement.GetAsync("key", token)).Found || !await replacement.IsReadyAsync(token))
        {
            throw new InvalidDataException("Reacquisition reused a destroyed proxy or retained stale data.");
        }
        await replacement.PutAsync("key", "replacement", token);
        try
        {
            await owner.DestroyAsync(token);
            throw new InvalidDataException("A stale handle destroyed a replacement cache.");
        }
        catch (ObjectDisposedException)
        {
            var observer = await reader.GetCacheAsync<string, string>(name, token);
            if ((await observer.GetAsync("key", token)).Value != "replacement")
            {
                throw new InvalidDataException("A stale destroy affected a new cache.");
            }
        }
        await replacement.RemoveAsync("key", token);
        Console.WriteLine("Verified cross-provider clear, truncate, explicit destruction and reacquisition.");
    }
}
