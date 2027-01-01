/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ExtendReadiness;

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
                Console.Error.WriteLine("The Java fixture did not stop within ten seconds.");
                Environment.ExitCode = 1;
            }
        }
        process.Dispose();
    }
}
