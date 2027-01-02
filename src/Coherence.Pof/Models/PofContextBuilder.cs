/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Reflection;

namespace Oracle.Coherence.Pof;

/// <summary>Build an independent registry of types authorized for deserialization.</summary>
public sealed class PofContextBuilder
{
    private readonly Dictionary<Type, Registration> _registrations = new();
    private readonly Dictionary<int, Type> _owners = new();
    private PofStringEncoding _encoding;
    private int _referenceLimit;
    private int _maxSequenceLength = 1_048_576;

    /// <summary>Choose the string encoding to use for writes. Readers accept either Java encoding.</summary>
    public PofContextBuilder WithStringEncoding(PofStringEncoding encoding)
    {
        if (encoding is not (PofStringEncoding.Utf8 or PofStringEncoding.ModifiedUtf8))
        {
            throw new ArgumentOutOfRangeException(nameof(encoding));
        }
        _encoding = encoding;
        return this;
    }

    /// <summary>Limit each materialized object array, collection or map on reads and writes.</summary>
    /// <param name="maxElements">The maximum element count, or entry count for maps. The default is 1,048,576.</param>
    public PofContextBuilder WithMaxSequenceLength(int maxElements)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxElements);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(maxElements, Array.MaxLength);
        _maxSequenceLength = maxElements;
        return this;
    }

    /// <summary>Preserve shared instances and cycles among non-evolvable portable models.</summary>
    /// <param name="maxReferences">Maximum distinct model identities in one value, including the root.</param>
    /// <remarks>
    /// The default is by-value serialization. Tracking requires a separate registry containing
    /// only plain <see cref="IPortableObject"/> models that consume every property.
    /// </remarks>
    public PofContextBuilder EnableReferences(int maxReferences = 65_536)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReferences);
        _referenceLimit = maxReferences;
        return this;
    }

    /// <summary>Register a flat PortableObjectSerializer model under its Java type ID.</summary>
    /// <remarks>Versioned models must implement <see cref="IEvolvablePortableObject"/>.</remarks>
    public PofContextBuilder Register<T>(int typeId, int version = 0) where T : class, IPortableObject, new()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(typeId);
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        if (typeof(T).IsDefined(typeof(PortableTypeAttribute), false))
        {
            throw new ArgumentException($"Use RegisterPortableType for {typeof(T)}.");
        }
        if (version != 0 && !typeof(IEvolvablePortableObject).IsAssignableFrom(typeof(T)))
        {
            throw new ArgumentException($"Versioned type {typeof(T)} must implement IEvolvablePortableObject.");
        }
        EnsureAvailable(typeId, typeof(T));
        _registrations.Add(typeof(T), new Registration(typeId, version, () => new T(), null));
        _owners.Add(typeId, typeof(T));
        return this;
    }

    /// <summary>Register an annotated model and its independently versioned hierarchy.</summary>
    /// <remarks>Register referenced models and any base classes used as standalone values separately.</remarks>
    public PofContextBuilder RegisterPortableType<T>() where T : class, IEvolvablePortableObject, new()
    {
        var levels = new Dictionary<int, Type>();
        var versions = new SortedDictionary<int, int>();
        int leafId = 0;
        for (Type? current = typeof(T); current != null && current != typeof(object); current = current.BaseType)
        {
            var metadata = current.GetCustomAttribute<PortableTypeAttribute>(false)
                ?? throw new ArgumentException($"Missing PortableType on hierarchy level {current}.");
            int id = metadata.Id;
            if (!levels.TryAdd(id, current) || _owners.TryGetValue(id, out Type? owner) && owner != current)
            {
                throw new ArgumentException($"Conflicting POF type ID {id} on {current}.");
            }
            versions.Add(id, metadata.Version);
            if (current == typeof(T))
            {
                leafId = id;
            }
        }
        if (_registrations.ContainsKey(typeof(T)))
        {
            throw new ArgumentException($"Duplicate POF registration for {typeof(T)}.");
        }
        // Commit only after validating every level, so a failed registration leaves the builder intact.
        foreach (var (id, type) in levels)
        {
            _owners[id] = type;
        }
        _registrations.Add(typeof(T), new Registration(leafId, 0, () => new T(), versions));
        return this;
    }

    /// <summary>Take an immutable snapshot. Later changes to the builder affect only future contexts.</summary>
    public PofContext Build()
    {
        // An opaque future field can contain an identity referenced by another field.
        // Never mix such models with a stream-local identity table.
        if (_referenceLimit != 0 && _registrations.Keys.Any(typeof(IEvolvablePortableObject).IsAssignableFrom))
        {
            throw new InvalidOperationException(
                "Reference tracking and evolvable models require separate POF contexts.");
        }
        return new(_registrations, _encoding, _referenceLimit, _maxSequenceLength);
    }

    private void EnsureAvailable(int typeId, Type type)
    {
        if (_registrations.ContainsKey(type) || _owners.ContainsKey(typeId))
        {
            throw new ArgumentException($"Duplicate POF registration for {type} or type ID {typeId}.");
        }
    }
}

/// <summary>Only explicitly registered concrete types have a factory.</summary>
internal sealed record Registration(int TypeId, int Version, Func<IPortableObject> Create,
    IReadOnlyDictionary<int, int>? Levels);
