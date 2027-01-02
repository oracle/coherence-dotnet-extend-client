/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Net.Security;
using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Client.Topics;
using Oracle.Coherence.Pof;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Oracle.Coherence.Client.Grpc.Protocol;
using Oracle.Coherence.Client.Processing;
using Operation = Oracle.Coherence.Client.Grpc.Protocol.ContinuousAggregationRequest.Types.Operation;

namespace Oracle.Coherence.Client.Grpc;

/// <summary>Connection and POF settings captured when the gRPC provider is selected.</summary>
public sealed class GrpcOptions
{
    /// <summary>Server cache factory scope. Empty selects the default scope.</summary>
    public string Scope { get; set; } = "";

    /// <summary>Standalone model registry. Omitting both POF options selects a fresh scalar context.</summary>
    public PofContext? PofContext { get; set; }

    /// <summary>Opt into classic XML models using the separately installed Extend compatibility adapter.</summary>
    public string? PofConfiguration { get; set; }

    /// <summary>Configure TLS for each HTTPS connection, including reconnects.</summary>
    public Action<SslClientAuthenticationOptions>? ConfigureTls { get; set; }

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
        var scope = options.Scope ?? throw new ArgumentException("Scope cannot be null.", nameof(configure));
        var pof = options.PofConfiguration;
        var models = options.PofContext;
        if (pof != null && models != null)
        {
            throw new ArgumentException("Select either a standalone POF context or classic POF XML.", nameof(configure));
        }
        var configureTls = options.ConfigureTls;
        if (configureTls != null && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("TLS options require an HTTPS endpoint.", nameof(endpoint));
        }
        var timeout = options.RequestTimeout;
        var heartbeat = options.HeartbeatInterval;
        ValidateInterval(timeout, nameof(options.RequestTimeout));
        ValidateInterval(heartbeat, nameof(options.HeartbeatInterval));
        return builder.UseProvider(async token =>
        {
            var init = CreateInit(scope, heartbeat);
            Task<GrpcConnection> Open(CancellationToken ct) =>
                GrpcConnection.ConnectAsync(endpoint, init, timeout, ct, configureTls);
            Task<GrpcConnection> OpenTopics(CancellationToken ct) =>
                GrpcConnection.OpenTopicStreamAsync(endpoint, scope, heartbeat, timeout, configureTls, ct);
            return await OpenSessionAsync(Open, token, models, pof, OpenTopics).ConfigureAwait(false);
        });
    }

    internal static async Task<GrpcSession> OpenSessionAsync(Func<CancellationToken, Task<GrpcConnection>> open,
        CancellationToken token, PofContext? models = null, string? configuration = null,
        Func<CancellationToken, Task<GrpcConnection>>? openTopics = null)
    {
        var context = configuration == null
            ? new StandaloneCodec(models ?? PofContext.CreateBuilder().Build())
            : FromClassicConfiguration(configuration);
        return new GrpcSession(await open(token).ConfigureAwait(false), context, open, openTopics);
    }

    // Only an explicit XML request can load this fixed, signed adapter. A pure
    // gRPC application never probes for the classic provider or changes transport.
    private static CacheCodec FromClassicConfiguration(string configuration)
    {
        const string adapter = "Oracle.Coherence.Client.Extend.Compatibility.ClassicPofCodec, " +
            "Coherence.Client.Extend, PublicKeyToken=0ada89708fdf1f9a";
        var type = System.Type.GetType(adapter, throwOnError: false)
            ?? throw new NotSupportedException("Classic POF XML requires Coherence.Client.Extend. " +
                "Use GrpcOptions.PofContext for standalone models.");
        return Activator.CreateInstance(type, configuration) as CacheCodec
            ?? throw new InvalidOperationException("The installed classic POF adapter is incompatible.");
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
        ProtocolVersion = 2, SupportedProtocolVersion = 1,
        Heartbeat = (long)heartbeat.TotalMilliseconds
    };
}

internal sealed partial class GrpcSession(GrpcConnection initial, CacheCodec context,
    Func<CancellationToken, Task<GrpcConnection>> connect,
    Func<CancellationToken, Task<GrpcConnection>>? openTopics = null) : ISessionTransport, ITopicSessionTransport
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task<GrpcConnection> _current = Task.FromResult(initial);
    private bool _closed;

    internal sealed record Binding(GrpcConnection Connection, int Id);

    internal async Task<Binding> AcquireAsync(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<GrpcConnection> current;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_current.IsCompleted)
            {
                var previous = _current.IsCompletedSuccessfully ? _current.Result : null;
                if (previous?.IsOpen != true)
                {
                    _current = ReplaceAsync(previous);
                }
            }
            current = _current;
        }

        var connection = await current.WaitAsync(token).ConfigureAwait(false);
        int id = await connection.EnsureAsync(name, token).ConfigureAwait(false);
        return new Binding(connection, id);
    }

    private async Task<GrpcConnection> ReplaceAsync(GrpcConnection? previous)
    {
        // Publish the shared task before invoking any application TLS callback.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (previous != null)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
        }
        return await connect(_shutdown.Token).ConfigureAwait(false);
    }

    public async Task<ICacheTransport> OpenCacheAsync(string name, CancellationToken token) =>
        CreateCache(name, await AcquireAsync(name, token).ConfigureAwait(false));

    // A temporary priming listener must not share the proxy for a full listener.
    internal Task<GrpcConnection> OpenPrimingAsync(CancellationToken token) => connect(token);

    internal GrpcCache CreateCache(string name, Binding binding) => new(this, context, name, binding);

    public async ValueTask DisposeAsync()
    {
        Task<GrpcConnection> current;
        lock (_gate)
        {
            _closed = true;
            current = _current;
        }
        await _shutdown.CancelAsync().ConfigureAwait(false);
        try
        {
            // ConnectAsync owns cleanup on failure, including a cancelled reconnect.
            await ((Task)current).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (current.IsCompletedSuccessfully)
            {
                await current.Result.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _shutdown.Dispose();
        }
    }
}

internal sealed partial class GrpcCache(GrpcSession session, CacheCodec context, string name, GrpcSession.Binding first)
    : ProcessorDispatch<byte[]>, ICacheTransport, IProcessorTransport
{
    private readonly CacheControls _controls = new(context);
    private GrpcSession.Binding _binding = first;

    public bool? IsDestroyed
    {
        get
        {
            var current = Volatile.Read(ref _binding);
            if (current.Connection.WasDestroyed(current.Id))
            {
                return true;
            }
            return current.Connection.IsOpen ? false : null;
        }
    }

    public async Task ClearAsync(bool truncate, CancellationToken token)
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        var request = new NamedCacheRequest
        {
            Type = truncate ? NamedCacheRequestType.Truncate : NamedCacheRequestType.Clear,
            CacheId = binding.Id
        };
        await binding.Connection.RequestBatchAsync(request, 0, token, name).ConfigureAwait(false);
    }

    public async Task DestroyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var binding = Volatile.Read(ref _binding);
        if (!binding.Connection.IsOpen || binding.Connection.WasDestroyed(binding.Id))
        {
            throw new InvalidOperationException("Destroy requires a live cache ID.");
        }
        var request = new NamedCacheRequest { Type = NamedCacheRequestType.Destroy, CacheId = binding.Id };
        try
        {
            await binding.Connection.RequestBatchAsync(request, 0, token, name).ConfigureAwait(false);
        }
        catch (UncertainMutationException)
        {
            binding.Connection.ForgetCache(name, binding.Id);
            throw;
        }
        binding.Connection.ForgetCache(name, binding.Id);
    }

    public async Task<bool> IsReadyAsync(CancellationToken token)
    {
        var response = await SendAsync(NamedCacheRequestType.IsReady, null, token).ConfigureAwait(false);
        return response.Message.Unpack<BoolValue>().Value;
    }

    public async Task<object?> ContinuousAggregationAsync(
        AggregateKind kind, AggregateAction action, CancellationToken token)
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        var payload = new ContinuousAggregationRequest
        {
            Operation = action switch
            {
                AggregateAction.Register => Operation.Register,
                AggregateAction.Query => Operation.Query,
                AggregateAction.Remove => Operation.Remove,
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            },
            Filter = Control(CacheControls.Always()),
            Aggregator = Control(CacheControls.Aggregate(kind))
        };
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.ContinuousAggregation, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        // Use the same negotiated connection for the version check and dispatch.
        if (action != AggregateAction.Query)
        {
            await binding.Connection.RequestBatchAsync(request, 0, token, name).ConfigureAwait(false);
            return null;
        }
        var response = await binding.Connection.RequestAsync(request, token).ConfigureAwait(false);
        var bytes = response.Message.Unpack<BytesValue>().Value;
        return Decode(bytes);
    }

    public async Task<CacheValue<object?>> GetAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var response = await SendAsync(NamedCacheRequestType.Get,
            new BytesValue { Value = Encode(key) }, token).ConfigureAwait(false);
        var entry = response.Message.Unpack<OptionalValue>();
        if (!entry.Present)
        {
            return default;
        }
        return new(true, Decode(entry.Value));
    }

    public async Task<IReadOnlyDictionary<TKey, object?>> GetAllAsync<TKey>(
        IReadOnlyCollection<TKey> keys, CancellationToken token) where TKey : notnull
    {
        var requested = new Dictionary<ByteString, TKey>(keys.Count);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            requested.TryAdd(Encode(key), key);
        }
        var payload = new CollectionOfBytesValues();
        payload.Values.Add(requested.Keys);
        var binding = await BindAsync(token).ConfigureAwait(false);
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.GetAll, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        var rows = await binding.Connection.RequestBatchAsync(request, requested.Count, token).ConfigureAwait(false);
        var result = new Dictionary<TKey, object?>(rows.Count);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var response = row.Message.Unpack<NamedCacheResponse>();
            if (response.Type != ResponseType.Message || response.CacheId != binding.Id ||
                response.Message == null || !response.Message.Is(BinaryKeyAndValue.Descriptor))
            {
                throw new InvalidDataException("Unexpected GetAll response type or cache ID.");
            }
            var entry = response.Message.Unpack<BinaryKeyAndValue>();
            if (!requested.Remove(entry.Key, out var key))
            {
                throw new InvalidDataException("Unexpected or duplicate key in GetAll response.");
            }
            result.Add(key, Decode(entry.Value));
        }
        return result;
    }

    public async Task PutAllAsync<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> entries, CancellationToken token)
        where TKey : notnull
    {
        var payload = new PutAllRequest();
        var keys = new HashSet<ByteString>();
        foreach (var (key, value) in entries)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(key);
            var binary = Encode(key);
            if (!keys.Add(binary))
            {
                throw new ArgumentException("Duplicate serialized key.", nameof(entries));
            }
            payload.Entries.Add(new BinaryKeyAndValue { Key = binary, Value = Encode(value) });
        }
        var binding = await BindAsync(token).ConfigureAwait(false);
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.PutAll, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        await binding.Connection.RequestBatchAsync(request, 0, token, name).ConfigureAwait(false);
    }

    public Task PutAsync(object key, object? value, long expiryMillis, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new PutRequest { Key = Encode(key), Value = Encode(value) };
        if (expiryMillis != 0)
        {
            request.Ttl = expiryMillis;
        }
        return SendAsync(NamedCacheRequestType.Put, request, token, name);
    }

    public async Task<IReadOnlyDictionary<TKey, TResult>> InvokeAllAsync<TKey, TResult>(IReadOnlyCollection<TKey> keys,
        ProcessorDefinition definition, CancellationToken token) where TKey : notnull
    {
        var batch = new ProcessorBatch<ByteString, TKey, TResult>(keys, key => Encode(key), token);
        var encoded = new CollectionOfBytesValues();
        encoded.Values.Add(batch.Keys);
        var payload = new ExecuteRequest
        {
            Agent = Control(CacheControls.Batch(definition)),
            Keys = new KeysOrFilter { Keys = encoded }
        };
        var binding = await BindAsync(token).ConfigureAwait(false);
        var request = new NamedCacheRequest
        {
            Type = NamedCacheRequestType.Invoke, CacheId = binding.Id, Message = Any.Pack(payload)
        };
        var replies = await binding.Connection.RequestBatchAsync(request, batch.Keys.Count, token,
            definition.Mutates ? name : null).ConfigureAwait(false);
        try
        {
            var decoder = definition.Decoder;
            foreach (var reply in replies)
            {
                token.ThrowIfCancellationRequested();
                var row = Payload(reply, binding.Id, allowMissingId: true).Unpack<BinaryKeyAndValue>();
                batch.Receive(row.Key, DecodeProcessor(row.Value, decoder, batch: true));
            }
            return batch.Complete();
        }
        catch (Exception error) when (definition.Mutates)
        {
            throw new UncertainMutationException(name, error);
        }
    }

    protected override byte[] CreateMutation(CacheValue<object?> expected, CacheValue<object?> replacement) =>
        _controls.Mutation(expected, replacement);

    protected override byte[] CreateProcessor(ProcessorDefinition definition) => CacheControls.Processor(definition);

    protected override async Task<TResult> InvokeCoreAsync<TResult>(object key, byte[] processor, bool mutation,
        Func<object?, TResult> read, ProcessorDecoder? decoder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var encoded = Encode(key);
        var request = new ExecuteRequest
        {
            Agent = Control(processor),
            Keys = new KeysOrFilter { Key = encoded }
        };
        var response = await SendAsync(NamedCacheRequestType.Invoke, request, token, mutation ? name : null).ConfigureAwait(false);
        try
        {
            var entry = response.Message.Unpack<BinaryKeyAndValue>();
            if (entry.Key != encoded)
            {
                throw new InvalidDataException("Mismatched processor response key.");
            }
            return read(DecodeProcessor(entry.Value, decoder, batch: false));
        }
        catch (Exception error) when (mutation)
        {
            throw new UncertainMutationException(name, error);
        }
    }

    private object? DecodeProcessor(ByteString result, ProcessorDecoder? decoder, bool batch) =>
        decoder == null || (result.IsEmpty && !batch) ? Decode(result) : decoder(result.Span, batch);

    public Task RemoveAsync(object key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return SendAsync(NamedCacheRequestType.Remove, new BytesValue { Value = Encode(key) }, token, name);
    }

    private async Task<GrpcSession.Binding> BindAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var binding = Volatile.Read(ref _binding);
        if (binding.Connection.WasDestroyed(binding.Id))
        {
            throw new InvalidOperationException("The cache was destroyed. Release this handle before reacquiring it.");
        }
        if (!binding.Connection.IsOpen)
        {
            var next = await session.AcquireAsync(name, token).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _binding, next, binding);
            binding = next;
        }

        return binding;
    }

    private async Task<NamedCacheResponse> SendAsync(NamedCacheRequestType type, IMessage? payload,
        CancellationToken token, string? mutation = null)
    {
        var binding = await BindAsync(token).ConfigureAwait(false);
        // Never retry after handing a request to a particular generation.
        var request = new NamedCacheRequest { Type = type, CacheId = binding.Id };
        if (payload != null)
        {
            request.Message = Any.Pack(payload);
        }
        return await binding.Connection.RequestAsync(request, token, mutation).ConfigureAwait(false);
    }

    // CacheService carries the Coherence binary envelope, including the serializer marker.
    private ByteString Encode(object? value) => Control(context.Serialize(value));

    private static ByteString Control(byte[] payload) => ByteString.CopyFrom(PofBinary.Wrap(payload));

    private object? Decode(ByteString bytes) =>
        bytes.IsEmpty ? null : context.Deserialize(PofBinary.Unwrap(bytes.Span, out _));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
