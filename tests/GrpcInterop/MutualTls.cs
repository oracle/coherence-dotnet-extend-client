/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Events;

using Tangosol.Net;
using Tangosol.Run.Xml;

namespace GrpcInterop;

internal static class MutualTls
{
    // The fixture owns a fresh CA for each run. No certificate is installed on the host.
    internal static void CreateCertificates(string directory)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Coherence Test CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        ca.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(ca.PublicKey, false));
        using var root = ca.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(2));
        File.WriteAllText(Path.Combine(directory, "ca.pem"), root.ExportCertificatePem());

        foreach (var server in new[] { true, false })
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(server ? "CN=localhost" : "CN=DotNetClient",
                key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, false));
            if (server)
            {
                var names = new SubjectAlternativeNameBuilder();
                names.AddIpAddress(IPAddress.Loopback);
                names.AddDnsName("localhost");
                request.CertificateExtensions.Add(names.Build());
            }
            using var cert = request.Create(root, now.AddMinutes(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
            if (server)
            {
                File.WriteAllText(Path.Combine(directory, "server.pem"), cert.ExportCertificatePem());
                File.WriteAllText(Path.Combine(directory, "server-key.pem"), key.ExportPkcs8PrivateKeyPem());
            }
            else
            {
                using var client = cert.CopyWithPrivateKey(key);
                File.WriteAllBytes(Path.Combine(directory, "client.pfx"), client.Export(X509ContentType.Pkcs12));
            }
        }
    }

    internal static async Task VerifyAsync(string directory)
    {
        var endpoint = new UriBuilder(Uri.UriSchemeHttps, IPAddress.Loopback.ToString(), 18846).Uri;
        using var root = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Path.Combine(directory, "ca.pem")));
        using var client = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "client.pfx"), null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        Task<ICoherenceSession> Connect(bool trust, bool identify) =>
            Coherence.CreateBuilder().UseGrpc(endpoint, options =>
                options.ConfigureTls = tls => Configure(tls, trust ? root : null, identify ? client : null))
                .ConnectAsync(deadline.Token);

        foreach (var trust in new[] { false, true })
        {
            try
            {
                await using var rejected = await Connect(trust, !trust);
                throw new InvalidDataException("Mutual TLS succeeded without both credentials and trust.");
            }
            catch (RpcException e) when (e.StatusCode is StatusCode.Unavailable or StatusCode.Internal)
            {
                Console.WriteLine(trust ? "Rejected missing client identity." : "Rejected untrusted server.");
            }
        }

        await using var session = await Connect(true, true);
        var cache = await session.GetCacheAsync<string, string>("tls-grpc", deadline.Token);
        await cache.PutAsync("key", "authenticated", deadline.Token);
        if ((await cache.GetAsync("key", deadline.Token)).Value != "authenticated")
        {
            throw new InvalidDataException("Mutual TLS cache round trip failed.");
        }
        await using (var primed = await cache.SubscribePrimedKeyAsync("key", cancellationToken: deadline.Token))
        {
            await using var changes = primed.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            await cache.RemoveAsync("key", deadline.Token);
            if (primed.Initial != new CacheValue<string>(true, "authenticated") ||
                !await changes.MoveNextAsync() || changes.Current.Kind != CacheEventKind.Deleted ||
                changes.Current.OldValue != primed.Initial)
            {
                throw new InvalidDataException("Mutual TLS priming failed or lost the old value.");
            }
        }
        Console.WriteLine("Verified isolated key priming over mutual TLS.");
        Console.WriteLine($"Mutual TLS passed on {Environment.Version}.");

        using var config = File.OpenText("tests/GrpcInterop/extend.xml");
        CacheFactory.Configure(XmlHelper.LoadXml(config), null);
        try
        {
            const string name = "grpc-faults";
            using var classic = CacheFactory.GetCache(name);
            await LostConfirmation.VerifyAsync(endpoint, classic, name, tls => Configure(tls, root, client));
        }
        finally
        {
            CacheFactory.Shutdown();
        }
    }

    private static void Configure(SslClientAuthenticationOptions tls, X509Certificate2? root, X509Certificate2? client)
    {
        if (root != null)
        {
            tls.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { root },
                // This single-use test CA has no revocation service.
                RevocationMode = X509RevocationMode.NoCheck
            };
        }
        if (client != null)
        {
            tls.ClientCertificates = new X509CertificateCollection { client };
        }
    }
}
