/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Grpc.Protocol;

namespace GrpcInterop;

/// <summary>Return a terminal response before the first request can be written.</summary>
internal sealed class ImmediateRejection : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Version = HttpVersion.Version20 });

    internal static async Task VerifyAsync(Uri endpoint, InitRequest init, TimeSpan timeout)
    {
        using var handler = new ImmediateRejection();
        var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = handler });
        try
        {
            await using var unexpected = await GrpcConnection.ConnectAsync(channel, init, timeout, default);
            throw new InvalidDataException("An immediately rejected stream connected successfully.");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unauthenticated)
        {
            Console.WriteLine("Immediate rejection preserved the gRPC status.");
        }
    }
}
