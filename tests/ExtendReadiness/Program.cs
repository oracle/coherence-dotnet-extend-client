/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;

if (args.Length != 2)
{
    throw new ArgumentException("Pass the current and legacy Coherence Java classpaths.");
}

string config = Path.GetTempFileName();
int port = FreePort();
string cluster = $"readiness-{Guid.NewGuid():N}";
try
{
    await File.WriteAllTextAsync(config, $"""
        <cache-config xmlns="http://schemas.tangosol.com/cache">
          <caching-scheme-mapping>
            <cache-mapping><cache-name>*</cache-name><scheme-name>remote</scheme-name></cache-mapping>
          </caching-scheme-mapping>
          <caching-schemes>
            <remote-cache-scheme>
              <scheme-name>remote</scheme-name><service-name>ReadinessClient</service-name>
              <initiator-config>
                <tcp-initiator><remote-addresses><socket-address>
                  <address>127.0.0.1</address><port>{port}</port>
                </socket-address></remote-addresses></tcp-initiator>
                <outgoing-message-handler><request-timeout>10s</request-timeout></outgoing-message-handler>
                <connect-timeout>10s</connect-timeout>
              </initiator-config>
            </remote-cache-scheme>
          </caching-schemes>
        </cache-config>
        """);
    await using var session = await Coherence.CreateBuilder().UseExtend(config).ConnectAsync();
    INamedCache<string, string> cache;
    int discovery = FreePort();
    using (var proxy = StartMember(args[0], discovery, storage: false, proxy: true))
    {
        await proxy.WaitForProxyAsync(port);
        cache = await session.GetCacheAsync<string, string>("readiness");
        if (await cache.IsReadyAsync() || cache.IsReleased || cache.IsDestroyed != false)
        {
            throw new InvalidOperationException("Expected a live cache without storage to report not ready.");
        }
        Console.WriteLine("No storage, live handle, readiness false.");
        using var storage = StartMember(args[0], discovery, storage: true, proxy: false);
        await UntilAsync(() => cache.IsReadyAsync(), "Storage did not become ready.");
        await cache.PutAsync("key", "available");
        Console.WriteLine("Storage joined, same handle ready and writable.");
    }

    // Drop the proxy before checking local state. Reading IsDestroyed must not reconnect.
    await UntilAsync(() => Task.FromResult(cache.IsDestroyed == null), "The disconnect was not observed.");
    using var legacy = StartMember(args[1], FreePort(), storage: true, proxy: true);
    await legacy.WaitForProxyAsync(port);
    try
    {
        await cache.IsReadyAsync();
        throw new InvalidOperationException("The older proxy cannot handle readiness.");
    }
    catch (NotSupportedException)
    {
        Console.WriteLine("Reconnected to the older proxy, readiness unsupported.");
    }
    await cache.PutAsync("key", "legacy");
    if ((await cache.GetAsync("key")).Value != "legacy" || cache.IsDestroyed != false)
    {
        throw new InvalidOperationException("Expected the recovered cache to support basic operations.");
    }
    Console.WriteLine("Same handle reads and writes after downgrade.");

    var classic = new Tangosol.Net.DefaultConfigurableCacheFactory(config);
    try
    {
        classic.DestroyCache(classic.EnsureCache(cache.Name));
        await UntilAsync(() => Task.FromResult(cache.IsDestroyed == true),
            "Expected the older proxy to notify the typed handle of remote destruction.");
        Console.WriteLine("Observed remote destruction on the older proxy.");
    }
    finally
    {
        classic.Shutdown();
    }
    await cache.ReleaseAsync();
}
catch (Exception error)
{
    // Unwind all member scopes even if a check fails.
    Console.Error.WriteLine(error);
    Environment.ExitCode = 1;
}
finally
{
    File.Delete(config);
}

Member StartMember(string classpath, int discoveryPort, bool storage, bool proxy)
{
    var start = new ProcessStartInfo("java")
    {
        UseShellExecute = false,
        ArgumentList =
        {
            "-Djava.net.preferIPv4Stack=true", "-Dcoherence.localhost=127.0.0.1", "-Dcoherence.wka=127.0.0.1",
            $"-Dcoherence.cluster={cluster}", $"-Dcoherence.clusterport={discoveryPort}",
            $"-Dcoherence.distributed.localstorage={storage}", "-Dcoherence.log.level=2",
            $"-Dtest.proxy={proxy}", $"-Dtest.port={port}", "-Dcoherence.cacheconfig=readiness-server.xml",
            "-cp", classpath + Path.PathSeparator + AppContext.BaseDirectory,
            "com.tangosol.net.DefaultCacheServer"
        }
    };
    return new Member(Process.Start(start) ?? throw new InvalidOperationException("Java failed to start."));
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static async Task UntilAsync(Func<Task<bool>> test, string failure)
{
    var clock = Stopwatch.StartNew();
    while (!await test())
    {
        if (clock.Elapsed > TimeSpan.FromSeconds(60))
        {
            throw new TimeoutException(failure);
        }
        await Task.Delay(150);
    }
}

internal sealed class Member(Process process) : IDisposable
{
    public async Task WaitForProxyAsync(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!process.HasExited)
        {
            using var probe = new TcpClient();
            try
            {
                await probe.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(150, timeout.Token);
            }
        }
        throw new InvalidOperationException($"Java proxy exited with code {process.ExitCode}.");
    }

    public void Dispose()
    {
        if (!process.HasExited)
        {
            process.Kill();
            if (!process.WaitForExit(10000))
            {
                throw new TimeoutException("The Java fixture did not stop.");
            }
        }
        process.Dispose();
    }
}
