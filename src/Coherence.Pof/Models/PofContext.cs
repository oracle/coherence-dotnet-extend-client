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
    private readonly int _referenceLimit;

    internal PofContext(Dictionary<Type, Registration> registrations, PofStringEncoding encoding, int referenceLimit)
    {
        _byType = new(registrations);
        _byId = registrations.Values.ToDictionary(r => r.TypeId);
        _encoding = encoding;
        _referenceLimit = referenceLimit;
    }

    /// <summary>Start an independent type registry with standard UTF-8 writes.</summary>
    public static PofContextBuilder CreateBuilder() => new();

    /// <summary>Encode one model or scalar without a cache envelope.</summary>
    public byte[] Serialize(object? value)
    {
        var graph = new WriteGraph(_referenceLimit);
        byte[] payload = WriteValue(value, 0, graph);
        if (graph.Failed)
        {
            throw new InvalidOperationException("A failed model write left an incomplete POF reference graph.");
        }
        return payload;
    }

    /// <summary>Decode exactly one model or scalar. Only registered CLR types can be instantiated.</summary>
    public object? Deserialize(ReadOnlySpan<byte> payload)
    {
        // Retained fields must never alias a caller-owned receive buffer.
        var input = payload;
        int id = PackedInteger.Read<int>(ref input);
        if (_referenceLimit != 0 && id is (PofTags.Identity or PofTags.Reference))
        {
            return ReadValue(payload.ToArray(), 0, new List<IPortableObject>());
        }
        // A reference-enabled reader can still consume ordinary by-value payloads.
        return id < 0 ? PofScalar.Deserialize(payload) : ReadValue(payload.ToArray(), 0, null);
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

    internal object? ReadValue(ReadOnlyMemory<byte> payload, int depth, List<IPortableObject>? references)
    {
        PofProperties.CheckDepth(depth);
        var input = payload.Span;
        int typeId = PackedInteger.Read<int>(ref input);
        ReferenceCursor? cursor = null;
        if (references != null && typeId is (PofTags.Identity or PofTags.Reference))
        {
            cursor = new ReferenceCursor(references.Count, _referenceLimit);
            if (typeId == PofTags.Reference)
            {
                int id = cursor.ReadReference(ref input);
                if (!input.IsEmpty)
                {
                    throw new InvalidDataException("Trailing data after a POF reference.");
                }
                return references[id - 1];
            }
            cursor.ReadDefinition(ref input);
            payload = payload[(payload.Length - input.Length)..];
            typeId = PackedInteger.Read<int>(ref input);
            if (typeId < 0)
            {
                throw new InvalidDataException("A POF identity must introduce a portable model.");
            }
        }
        if (typeId < 0)
        {
            return PofScalar.Deserialize(payload.Span);
        }
        if (!_byId.TryGetValue(typeId, out var registration))
        {
            throw new NotSupportedException($"POF type {typeId} is not registered.");
        }

        var root = PofProperties.Parse(payload, depth, cursor);
        var instance = registration.Create();
        if (instance is IEvolvablePortableObject model)
        {
            var state = new ModelState(typeId, root.Version);
            if (registration.Levels == null)
            {
                ReadLevel(model, root, depth, state);
            }
            else
            {
                ReadHierarchy(model, root, registration.Levels, depth, state);
            }
            GetEvolution(model).Attach(state);
        }
        else
        {
            // Java's PortableObjectSerializer registers the instance before reading its
            // fields. Back references to the parent or the object itself are now legal.
            references?.Add(instance);
            instance.ReadExternal(new PropertyReader(this, root, depth, references));
            if (root.Version != 0 || root.Fields.Count != 0)
            {
                throw new InvalidDataException(
                    $"Type {typeId} requires IEvolvablePortableObject to preserve incoming data.");
            }
        }
        return instance;
    }

    private void ReadHierarchy(IEvolvablePortableObject instance, PofProperties root,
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

    private void ReadLevel(IEvolvablePortableObject instance, PofProperties properties, int depth, ModelState state)
    {
        instance.ReadExternal(new PropertyReader(this, properties, depth, null));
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

    internal byte[] WriteValue(object? value, int depth, WriteGraph graph)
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
        if (!graph.Begin(model, out int identity))
        {
            return WriteGraph.Reference(identity);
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
        catch when (identity != 0)
        {
            graph.Failed = true;
            throw;
        }
        finally
        {
            graph.End(model);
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
            model.WriteExternal(new PropertyWriter(this, fields, levelDepth, graph));
            return fields.Encode(identity);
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
