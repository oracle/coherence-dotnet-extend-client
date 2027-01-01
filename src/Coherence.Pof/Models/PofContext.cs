/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>An immutable registry for standalone POF scalars and explicitly registered model types.</summary>
/// <remarks>Use a separate context per schema. Serialize raw POF here and apply cache framing separately.</remarks>
public sealed class PofContext
{
    private readonly Dictionary<Type, Registration> _byType;
    private readonly Dictionary<int, Registration> _byId;
    private readonly PofStringEncoding _encoding;

    internal PofContext(Dictionary<Type, Registration> registrations, PofStringEncoding encoding)
    {
        _byType = new(registrations);
        _byId = registrations.Values.ToDictionary(r => r.TypeId);
        _encoding = encoding;
    }

    /// <summary>Start an independent type registry with standard UTF-8 writes.</summary>
    public static PofContextBuilder CreateBuilder() => new();

    /// <summary>Encode one model or scalar without a cache envelope.</summary>
    public byte[] Serialize(object? value) => WriteValue(value, 0, new(ReferenceEqualityComparer.Instance));

    /// <summary>Decode exactly one model or scalar. Only registered CLR types can be instantiated.</summary>
    public object? Deserialize(ReadOnlySpan<byte> payload)
    {
        // Retained fields must never alias a caller-owned receive buffer.
        var input = payload;
        int id = PackedInteger.Read<int>(ref input);
        return id < 0 ? PofScalar.Deserialize(payload) : ReadValue(payload.ToArray(), 0);
    }

    /// <summary>Decode a value and require it to match the requested CLR type.</summary>
    public T? Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        object? value = Deserialize(payload);
        if (value == null && default(T) is null)
        {
            return default;
        }
        return value is T result ? result
            : throw new InvalidCastException($"The POF value is not assignable to {typeof(T)}.");
    }

    internal object? ReadValue(ReadOnlyMemory<byte> payload, int depth)
    {
        PofProperties.CheckDepth(depth);
        var input = payload.Span;
        int typeId = PackedInteger.Read<int>(ref input);
        if (typeId < 0)
        {
            return PofScalar.Deserialize(payload.Span);
        }
        if (!_byId.TryGetValue(typeId, out var registration))
        {
            throw new NotSupportedException($"POF type {typeId} is not registered.");
        }

        var root = PofProperties.Parse(payload, depth);
        var instance = registration.Create();
        var state = new ModelState(typeId, root.Version);
        if (registration.Levels == null)
        {
            ReadLevel(instance, root, depth, state);
        }
        else
        {
            ReadHierarchy(instance, root, registration.Levels, depth, state);
        }
        if (instance is IEvolvablePortableObject model)
        {
            GetEvolution(model).Attach(state);
        }
        return instance;
    }

    private void ReadHierarchy(IPortableObject instance, PofProperties root,
        IReadOnlyDictionary<int, int> levels, int depth, ModelState state)
    {
        if (!root.Fields.ContainsKey(root.TypeId))
        {
            throw new InvalidDataException($"Missing nested POF level for type {root.TypeId}.");
        }
        foreach (var (id, data) in root.Fields)
        {
            var input = data.Span;
            if (PackedInteger.Read<int>(ref input) != id)
            {
                throw new InvalidDataException($"Nested POF type does not match level {id}.");
            }
            if (levels.ContainsKey(id))
            {
                ReadLevel(instance, PofProperties.Parse(data, depth + 1), depth + 1, state);
            }
            else
            {
                // The outer parse has validated the complete user type. Preserve it as a
                // unit, even if the registry knows a different model with this type ID.
                int version = PackedInteger.Read<int>(ref input);
                state.Levels.Add(id, new LevelState(version, null, data.ToArray()));
            }
        }
    }

    private void ReadLevel(IPortableObject instance, PofProperties properties, int depth, ModelState state)
    {
        instance.ReadExternal(new PropertyReader(this, properties, depth));
        if (instance is not IEvolvablePortableObject)
        {
            if (properties.Version != 0 || properties.Fields.Count != 0)
            {
                throw new InvalidDataException(
                    $"Type {properties.TypeId} requires IEvolvablePortableObject to preserve incoming data.");
            }
            return;
        }
        // Retain only unread slices, so a single small future field does not retain a large parent graph.
        var unread = properties.Fields.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
        state.Levels.Add(properties.TypeId, new LevelState(properties.Version, unread, null));
    }

    private static PofEvolution GetEvolution(IEvolvablePortableObject model)
    {
        var evolution = model.Evolution;
        if (evolution == null || !ReferenceEquals(evolution, model.Evolution))
        {
            throw new InvalidOperationException("An evolvable model must retain one permanent PofEvolution instance.");
        }
        return evolution;
    }

    internal byte[] WriteValue(object? value, int depth, HashSet<IPortableObject> active)
    {
        PofProperties.CheckDepth(depth);
        if (value is not IPortableObject model)
        {
            return PofScalar.Serialize(value, _encoding);
        }
        if (!_byType.TryGetValue(model.GetType(), out var registration))
        {
            throw new NotSupportedException($"CLR type {model.GetType()} is not registered.");
        }
        var state = model is IEvolvablePortableObject evolving ? GetEvolution(evolving).State : null;
        if (state != null && state.TypeId != registration.TypeId)
        {
            throw new InvalidOperationException("Cannot transfer retained properties to a different POF type ID.");
        }
        if (!active.Add(model))
        {
            throw new NotSupportedException("Object cycles require a reference-aware POF codec.");
        }
        try
        {
            if (registration.Levels == null)
            {
                return WriteLevel(registration.TypeId, registration.Version, depth);
            }

            var root = new PofProperties(registration.TypeId, state?.OuterVersion ?? 0);
            if (state != null)
            {
                foreach (var (id, level) in state.Levels)
                {
                    if (level.Opaque != null)
                    {
                        root.AddRetained(id, level.Opaque, depth + 1);
                    }
                }
            }
            foreach (var (id, version) in registration.Levels)
            {
                root.Fields.Add(id, WriteLevel(id, version, depth + 1));
            }
            return root.Encode();
        }
        finally
        {
            active.Remove(model);
        }

        byte[] WriteLevel(int id, int version, int levelDepth)
        {
            PofProperties.CheckDepth(levelDepth);
            var previous = state?.Levels.GetValueOrDefault(id);
            var fields = new PofProperties(id, Math.Max(version, previous?.Version ?? 0));
            if (previous?.Unread != null)
            {
                foreach (var (index, bytes) in previous.Unread)
                {
                    fields.AddRetained(index, bytes, levelDepth + 1);
                }
            }
            model.WriteExternal(new PropertyWriter(this, fields, levelDepth, active));
            return fields.Encode();
        }
    }
}

internal sealed class ModelState(int typeId, int outerVersion)
{
    internal int TypeId { get; } = typeId;
    internal int OuterVersion { get; } = outerVersion;
    internal Dictionary<int, LevelState> Levels { get; } = new();
}

internal sealed record LevelState(int Version, Dictionary<int, byte[]>? Unread, byte[]? Opaque);
