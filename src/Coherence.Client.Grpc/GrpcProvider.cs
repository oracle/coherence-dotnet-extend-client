/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Grpc.Protocol;
using Tangosol.Util;
using Tangosol.IO.Pof;

namespace Oracle.Coherence.Client.Grpc;

/// <summary>Connection and POF settings captured when the gRPC provider is selected.</summary>
public sealed class GrpcOptions
{
    /// <summary>Server cache factory scope. Empty selects the default scope.</summary>
    public string Scope { get; set; } = "";

    /// <summary>POF configuration file or assembly resource. Defaults to the application registry.</summary>
    public string? PofConfiguration { get; set; }

    /// <summary>Maximum wait for each initialization, heartbeat or cache response.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Interval between acknowledged heartbeats.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Connect a typed session to a Coherence ProxyService endpoint.</summary>
public static class GrpcProvider
{
    /// <summary>Use CacheService over HTTP/2 with POF. No provider fallback or write replay.</summary>
    public static CoherenceBuilder UseGrpc(this CoherenceBuilder builder, Uri endpoint,
        Action<GrpcOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.PathAndQuery != "/" || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0)
        {
            throw new ArgumentException("Use an HTTP or HTTPS server address without a path or credentials.", nameof(endpoint));
        }

        var options = new GrpcOptions();
        configure?.Invoke(options);
        var scope = options.Scope ?? throw new ArgumentNullException(nameof(options.Scope));
        var pof = options.PofConfiguration;
        var timeout = options.RequestTimeout;
        var heartbeat = options.HeartbeatInterval;
        ValidateInterval(timeout, nameof(options.RequestTimeout));
        ValidateInterval(heartbeat, nameof(options.HeartbeatInterval));
        return builder.UseProvider(async token =>
        {
            var context = ConfigurablePofContext.CreateIsolated(pof, _ => { });
            var init = CreateInit(scope, heartbeat);
            var connection = await GrpcConnection.ConnectAsync(endpoint, init, timeout, token).ConfigureAwait(false);
            return new GrpcSession(connection, context);
        });
    }

    private static void ValidateInterval(TimeSpan value, string name)
    {
        if (value.TotalMilliseconds is < 1 or > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(name, "Choose a positive interval in milliseconds.");
        }
    }

    internal static InitRequest CreateInit(string scope, TimeSpan heartbeat) => new()
    {
        Scope = scope, Format = "pof", Protocol = "CacheService",
        ProtocolVersion = 1, SupportedProtocolVersion = 1,
        Heartbeat = (long)heartbeat.TotalMilliseconds
    };
}

internal sealed class GrpcSession : ISessionTransport
{
    private readonly GrpcConnection _connection;
    private readonly IPofContext _context;
    // CacheService v1 owns cache IDs for the stream lifetime. Releasing a
    // local handle must neither destroy shared data nor allocate another proxy.
    private readonly ConcurrentDictionary<string, int> _ids = new(StringComparer.Ordinal);

    internal GrpcSession(GrpcConnection connection, IPofContext context)
    {
        _connection = connection;
        _context = context;
        _connection.Destroyed += OnDestroyed;
    }

    private void OnDestroyed(int id)
    {
        foreach (var pair in _ids)
        {
            if (pair.Value == id)
            {
                _ids.TryRemove(pair);
            }
        }
    }

    public async Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token)
    {
        if (!_ids.TryGetValue(name, out int id))
        {
            var request = new NamedCacheRequest
            {
                Type = NamedCacheRequestType.EnsureCache,
                Message = Any.Pack(new EnsureCacheRequest { Cache = name })
            };
            var response = await _connection.RequestAsync(request, token).ConfigureAwait(false);
            id = response.CacheId;
            _ids[name] = id;
        }
        return new GrpcCache(_connection, _context, name, id);
    }

    public ValueTask DisposeAsync()
    {
        _connection.Destroyed -= OnDestroyed;
        return _connection.DisposeAsync();
    }
}

internal sealed class GrpcCache(GrpcConnection connection, IPofContext context, string name, int id)
    : ICacheTransport
{
    public async Task<CacheValue<object?>> GetAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var response = await connection.RequestAsync(Create(NamedCacheRequestType.Get,
            new BytesValue { Value = Encode(key) }), token).ConfigureAwait(false);
        var entry = response.Message.Unpack<OptionalValue>();
        if (!entry.Present)
        {
            return default;
        }
        return new(true, SerializationHelper.FromBinary(new Binary(entry.Value.ToByteArray()), context));
    }

    public Task PutAsync(object key, object? value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return connection.RequestAsync(Create(NamedCacheRequestType.Put,
            new PutRequest { Key = Encode(key), Value = Encode(value) }), token, name);
    }

    public Task RemoveAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return connection.RequestAsync(Create(NamedCacheRequestType.Remove,
            new BytesValue { Value = Encode(key) }), token, name);
    }

    private NamedCacheRequest Create(NamedCacheRequestType type, IMessage payload) =>
        new() { Type = type, CacheId = id, Message = Any.Pack(payload) };

    // CacheService carries the Coherence binary envelope, including the serializer marker.
    private ByteString Encode(object? value) =>
        ByteString.CopyFrom(SerializationHelper.ToBinary(value, context).ToByteArray());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
