/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Security.Principal;

using Tangosol.Net;
using Tangosol.Net.Impl;

namespace Oracle.Coherence.Client.Extend;

/// <summary>Configure an isolated Extend client using classic cache XML.</summary>
public static class ExtendProvider
{
    /// <summary>
    /// Use a file or assembly resource containing the cache configuration.
    /// The proxy connection is established on first cache acquisition.
    /// </summary>
    public static CoherenceBuilder UseExtend(this CoherenceBuilder builder, string configuration)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        return builder.UseProvider(token => Task.Run<ISessionTransport>(
            () => new ExtendSession(configuration), token));
    }
}

internal sealed class ExtendSession(string configuration) : ISessionTransport
{
    private readonly DefaultConfigurableCacheFactory _factory = new(configuration);
    private readonly IPrincipal? _principal = Thread.CurrentPrincipal;

    public Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token)
    {
        // Classic scheme resolution and opening the initial channel are synchronous.
        // Keep these lifecycle calls off the caller's context. Data operations use Send.
        return Task.Run<ICacheTransport>(() =>
        {
            Thread.CurrentPrincipal = _principal;
            var cache = _factory.EnsureCache(name);
            try
            {
                token.ThrowIfCancellationRequested();
                var inner = cache is SafeNamedCache safe ? safe.NamedCache : cache;
                if (inner is not RemoteNamedCache remote)
                {
                    throw new NotSupportedException($"Cache '{name}' requires a remote-cache-scheme.");
                }
                return new ExtendCache(remote, () => Release(cache));
            }
            catch
            {
                _factory.ReleaseCache(cache);
                throw;
            }
        }, token);
    }

    private void Release(INamedCache cache)
    {
        Thread.CurrentPrincipal = _principal;
        _factory.ReleaseCache(cache);
    }

    public ValueTask DisposeAsync() => new(Task.Run(() =>
    {
        Thread.CurrentPrincipal = _principal;
        _factory.Shutdown();
    }));
}
