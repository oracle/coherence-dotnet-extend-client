/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Buffers;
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
    private readonly int _maxSequenceLength;

    internal PofContext(Dictionary<Type, Registration> registrations, PofStringEncoding encoding,
        int referenceLimit, int maxSequenceLength)
    {
        _byType = new(registrations);
        _byId = registrations.Values.ToDictionary(r => r.TypeId);
        _encoding = encoding;
        _referenceLimit = referenceLimit;
        _maxSequenceLength = maxSequenceLength;
    }

    /// <summary>Start an independent type registry with standard UTF-8 writes.</summary>
    public static PofContextBuilder CreateBuilder() => new();

    /// <summary>Encode a model, scalar, sequence or map without a cache envelope.</summary>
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

    /// <summary>Decode one model, scalar, sequence or map. Only registered model types can be instantiated.</summary>
    public object? Deserialize(ReadOnlySpan<byte> payload)
    {
        // Retained fields must never alias a caller-owned receive buffer.
        var input = payload;
        int id = PackedInteger.Read<int>(ref input);
        if (id is PofTags.Array or PofTags.Collection or PofTags.Map or PofTags.Identity or PofTags.Reference)
        {
            var references = _referenceLimit == 0 ? null : new List<IPortableObject>();
            return ReadValue(payload.ToArray(), 0, references);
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
        if (typeId is PofTags.Array or PofTags.Collection or PofTags.Map)
        {
            return ReadSequence(payload[(payload.Length - input.Length)..], typeId, depth, references);
        }
        if (references != null && typeId == PofTags.Reference)
        {
            int id = new ReferenceCursor(references.Count, _referenceLimit).ReadReference(ref input);
            if (!input.IsEmpty)
            {
                throw new InvalidDataException("Trailing data after a POF reference.");
            }
            return references[id - 1];
        }
        if (references != null && typeId == PofTags.Identity)
        {
            var cursor = new ReferenceCursor(references.Count, _referenceLimit);
            cursor.ReadDefinition(ref input);
            return ReadModel(payload[(payload.Length - input.Length)..], depth, references, cursor);
        }
        return typeId < 0 ? PofScalar.Deserialize(payload.Span) : ReadModel(payload, depth, null, null);
    }

    private IPortableObject ReadModel(ReadOnlyMemory<byte> payload, int depth,
        List<IPortableObject>? references, ReferenceCursor? cursor)
    {
        var root = PofProperties.Parse(payload, depth, cursor);
        int typeId = root.TypeId;
        if (!_byId.TryGetValue(typeId, out var registration))
        {
            throw new NotSupportedException($"POF type {typeId} is not registered.");
        }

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

    private object ReadSequence(ReadOnlyMemory<byte> body, int tag, int depth, List<IPortableObject>? references)
    {
        var cursor = references == null ? null : new ReferenceCursor(references.Count, _referenceLimit);
        // Delimit the entire sequence before constructing any of its models. A reference-
        // enabled reader can also consume ordinary by-value sequences from peers.
        int[] offsets = PofProperties.SequenceOffsets(body.Span, depth, _maxSequenceLength, cursor, tag == PofTags.Map);
        if (cursor?.IsByValue == true)
        {
            references = null;
        }
        if (tag == PofTags.Map)
        {
            return ReadMap(body, offsets, depth, references);
        }
        int count = offsets.Length - 1;
        if (tag == PofTags.Array)
        {
            var array = new object?[count];
            for (int i = 0; i < count; i++)
            {
                array[i] = ReadElement(i);
            }
            return array;
        }
        var list = new List<object?>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(ReadElement(i));
        }
        return list;

        object? ReadElement(int i) => ReadValue(body[offsets[i]..offsets[i + 1]], depth + 1, references);
    }

    private PofMap ReadMap(ReadOnlyMemory<byte> body, int[] offsets, int depth, List<IPortableObject>? references)
    {
        var map = new PofMap();
        // Never run a user type's constructor or equality methods to resolve a map key.
        for (int i = 0; i < offsets.Length - 1; i += 2)
        {
            map.Reserve(PofScalar.Deserialize(body.Span[offsets[i]..offsets[i + 1]]));
        }
        // Use the same table as the containing model and visit values in wire order.
        for (int i = 1; i < offsets.Length - 1; i += 2)
        {
            var value = ReadValue(body[offsets[i]..offsets[i + 1]], depth + 1, references);
            map.SetValueAt(i / 2, value);
        }
        return map;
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

    private byte[] WriteSequence<T>(IReadOnlyCollection<T> sequence, int tag, int depth, WriteGraph graph)
    {
        PofProperties.CheckSequenceLength(sequence.Count, _maxSequenceLength, tag == PofTags.Map);
        graph.BeginSequence(sequence);
        try
        {
            var output = new ArrayBufferWriter<byte>();
            output.Advance(PackedInteger.Encode(output.GetSpan(1), tag));
            output.Advance(PackedInteger.Encode(output.GetSpan(5), sequence.Count));
            if (sequence is PofMap map)
            {
                foreach (var (key, value) in map)
                {
                    output.Write(WriteValue(key, depth + 1, graph));
                    output.Write(WriteValue(value, depth + 1, graph));
                }
            }
            else
            {
                foreach (var element in sequence)
                {
                    output.Write(WriteValue(element, depth + 1, graph));
                }
            }
            return output.WrittenSpan.ToArray();
        }
        catch when (_referenceLimit != 0)
        {
            // A failed sequence may already own identities that later properties reference.
            graph.Failed = true;
            throw;
        }
        finally
        {
            graph.EndSequence(sequence);
        }
    }

    internal byte[] WriteValue(object? value, int depth, WriteGraph graph)
    {
        PofProperties.CheckDepth(depth);
        if (value is PofMap map)
        {
            return WriteSequence(map, PofTags.Map, depth, graph);
        }
        if (value is object?[] array && value.GetType() == typeof(object[]))
        {
            return WriteSequence(array, PofTags.Array, depth, graph);
        }
        if (value is List<object?> list && value.GetType() == typeof(List<object>))
        {
            return WriteSequence(list, PofTags.Collection, depth, graph);
        }
        return value is IPortableObject model
            ? WriteModel(model, depth, graph)
            : PofScalar.Serialize(value, _encoding);
    }

    private byte[] WriteModel(IPortableObject model, int depth, WriteGraph graph)
    {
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
            state?.RestoreUnknownLevels(root, depth + 1);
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

    internal void RestoreUnknownLevels(PofProperties root, int depth)
    {
        foreach (var (id, level) in Levels)
        {
            if (level.Opaque != null)
            {
                root.AddRetained(id, level.Opaque, depth);
            }
        }
    }
}

internal sealed record LevelState(int Version, Dictionary<int, byte[]>? Unread, byte[]? Opaque);
