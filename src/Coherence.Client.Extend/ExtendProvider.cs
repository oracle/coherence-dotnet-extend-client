/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Security.Principal;

using Oracle.Coherence.Client.Topics;
using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;

namespace Oracle.Coherence.Client.Extend;

/// <summary>Configure an isolated Extend client using classic cache XML.</summary>
public static class ExtendProvider
{
    /// <summary>
    /// Use a file or assembly resource containing the cache configuration.
    /// The cache connection opens on first cache acquisition. Topics use a
    /// separate connection to the proxy selected by the topic name in this XML.
    /// A proxy that rejects the topic protocols can still serve cache requests.
    /// </summary>
    public static CoherenceBuilder UseExtend(this CoherenceBuilder builder, string configuration) =>
        builder.UseExtend(configuration, null);

    /// <summary>Configure Extend with a private snapshot of the specified POF registrations.</summary>
    public static CoherenceBuilder UseExtend(this CoherenceBuilder builder, string configuration,
        Action<ExtendOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        var options = new ExtendOptions();
        configure?.Invoke(options);
        var apply = options.Snapshot();
        return builder.UseProvider(token => Task.Run<ISessionTransport>(() =>
        {
            var factory = new DefaultConfigurableCacheFactory(configuration);
            try
            {
                apply(factory);
                token.ThrowIfCancellationRequested();
                return new ExtendSession(factory);
            }
            catch
            {
                factory.Shutdown();
                throw;
            }
        }, token));
    }
}

internal sealed class ExtendSession(DefaultConfigurableCacheFactory factory) : ISessionTransport, ITopicSessionTransport
{
    private Task _pendingCleanup = Task.CompletedTask;
    private readonly IPrincipal? _principal = Thread.CurrentPrincipal;

    public Task<ITopicTransport> OpenTopicAsync(string name, CancellationToken token) =>
        ExtendTopic.OpenAsync(factory, name, _principal, token);

    public async Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token)
    {
        // Classic scheme resolution and opening the initial channel are synchronous.
        // Keep these lifecycle calls off the caller's context. Data operations use Send.
        await _pendingCleanup.WaitAsync(token).ConfigureAwait(false);
        var opening = Task.Run<ICacheTransport>(() =>
        {
            Thread.CurrentPrincipal = _principal;
            var cache = factory.EnsureCache(name);
            try
            {
                token.ThrowIfCancellationRequested();
                var inner = cache is SafeNamedCache safe ? safe.NamedCache : cache;
                if (inner is not RemoteNamedCache remote)
                {
                    throw new NotSupportedException($"Cache '{name}' requires a remote-cache-scheme.");
                }
                return new ExtendCache(remote, () =>
                {
                    Thread.CurrentPrincipal = _principal;
                    return cache is SafeNamedCache wrapper
                        ? (RemoteNamedCache) wrapper.RunningNamedCache
                        : throw new ConnectionException("Extend cache has no reconnectable service.");
                }, () => Release(cache));
            }
            catch
            {
                factory.ReleaseCache(cache);
                throw;
            }
        }, token);
        try
        {
            return await opening.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The classic connection attempt may still finish. Don't let it
            // release a new generation of the same cache after reacquisition.
            _pendingCleanup = DrainCancelledOpenAsync(opening);
            throw;
        }
    }

    private static async Task DrainCancelledOpenAsync(Task<ICacheTransport> opening)
    {
        ICacheTransport cache;
        try
        {
            cache = await opening.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed open already released any partial acquisition.
            return;
        }
        await cache.DisposeAsync().ConfigureAwait(false);
    }

    private void Release(INamedCache cache)
    {
        Thread.CurrentPrincipal = _principal;
        factory.ReleaseCache(cache);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _pendingCleanup.ConfigureAwait(false);
        }
        finally
        {
            await Task.Run(() =>
            {
                Thread.CurrentPrincipal = _principal;
                factory.Shutdown();
            }).ConfigureAwait(false);
        }
    }
}
