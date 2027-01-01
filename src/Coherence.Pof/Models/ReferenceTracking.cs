/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>One write operation. Use CLR identity even for models that override Equals.</summary>
internal sealed class WriteGraph(int limit)
{
    private readonly Dictionary<IPortableObject, int> _models = new(ReferenceEqualityComparer.Instance);

    private HashSet<object>? _activeSequences;

    // Java gives identities to user types, never to these containers. Their elements
    // still share the surrounding graph, including references to enclosing models.
    internal void BeginSequence(object sequence)
    {
        _activeSequences ??= new(ReferenceEqualityComparer.Instance);
        if (!_activeSequences.Add(sequence))
        {
            throw new NotSupportedException("POF object arrays and collections cannot refer to themselves.");
        }
    }

    internal void EndSequence(object sequence) => _activeSequences?.Remove(sequence);

    // A failed child may have allocated IDs whose definitions were never written.
    // Never return such a graph, even if a model catches a child writer exception.
    internal bool Failed { get; set; }

    internal bool Begin(IPortableObject model, out int identity)
    {
        if (_models.TryGetValue(model, out identity))
        {
            if (limit == 0)
            {
                throw new NotSupportedException("Object cycles require reference tracking.");
            }
            return false;
        }
        if (limit != 0 && _models.Count >= limit)
        {
            throw new InvalidDataException($"The POF graph exceeds {limit} model identities.");
        }

        // Java assigns consecutive identities starting at one, before visiting children.
        identity = limit == 0 ? 0 : _models.Count + 1;
        _models.Add(model, identity);
        return true;
    }

    internal void End(IPortableObject model)
    {
        // The default by-value codec tracks only the active path for cycle detection.
        if (limit == 0)
        {
            _models.Remove(model);
        }
    }

    internal static byte[] Reference(int identity)
    {
        Span<byte> bytes = stackalloc byte[6];
        int length = PackedInteger.Encode(bytes, PofTags.Reference);
        length += PackedInteger.Encode(bytes[length..], identity);
        return bytes[..length].ToArray();
    }
}

/// <summary>Validate Java's dense identity sequence without allocating from wire IDs.</summary>
/// <remarks>
/// Each property scan starts at the number of instances already constructed. It validates
/// all nested definitions and back references before invoking a model constructor. The
/// actual instances are registered by the reader in that same property order.
/// </remarks>
internal sealed class ReferenceCursor(int count, int limit)
{
    // A root array or collection has no mode marker. Its first user type determines
    // the mode. Never mix unmarked user types and numbered definitions in one graph.
    internal bool IsByValue { get; private set; }

    internal void ReadUnmarkedModel()
    {
        if (count != 0)
        {
            throw new InvalidDataException("An unmarked user type cannot occur inside a POF reference graph.");
        }
        IsByValue = true;
    }

    internal void ReadDefinition(ref ReadOnlySpan<byte> input)
    {
        if (IsByValue)
        {
            throw new InvalidDataException("A reference definition cannot occur inside a by-value graph.");
        }
        int id = PackedInteger.Read<int>(ref input);
        if (count >= limit)
        {
            throw new InvalidDataException($"The POF graph exceeds {limit} model identities.");
        }
        if (id != count + 1)
        {
            throw new InvalidDataException("POF model identities must start at one and be consecutive.");
        }
        count++;
    }

    internal int ReadReference(ref ReadOnlySpan<byte> input)
    {
        int id = PackedInteger.Read<int>(ref input);
        if (id < 1 || id > count)
        {
            throw new InvalidDataException($"Undefined or forward POF reference {id}.");
        }
        return id;
    }
}
