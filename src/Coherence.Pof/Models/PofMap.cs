/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

namespace Oracle.Coherence.Pof;

/// <summary>An insertion-ordered, non-uniform POF map with nullable scalar keys.</summary>
/// <remarks>
/// Keys retain their scalar type. As in Java, positive and negative floating-point
/// zero are distinct keys. Values can be any type supported by the active context.
/// Use <see cref="TryGetValue"/> to distinguish a missing key from a stored null.
/// </remarks>
public sealed class PofMap : IReadOnlyDictionary<object?, object?>
{
    private readonly OrderedDictionary<ScalarKey, object?> _entries = new();

    /// <summary>Get a value or insert or replace it without moving an existing key.</summary>
    public object? this[object? key]
    {
        get => _entries[Key(key)];
        set => _entries[Key(key)] = value;
    }

    /// <summary>The number of mappings, including entries with a null key or value.</summary>
    public int Count => _entries.Count;

    /// <summary>The keys in insertion order.</summary>
    public IEnumerable<object?> Keys => _entries.Keys.Select(key => key.Value);

    /// <summary>The values in insertion order.</summary>
    public IEnumerable<object?> Values => _entries.Values;

    /// <summary>Add a new mapping. Duplicate keys throw an <see cref="ArgumentException"/>.</summary>
    public void Add(object? key, object? value) => _entries.Add(Key(key), value);

    /// <summary>Return whether this key has a mapping, including one to null.</summary>
    public bool ContainsKey(object? key) => _entries.ContainsKey(Key(key));

    /// <summary>Return whether this key is present and, if so, its possibly null value.</summary>
    public bool TryGetValue(object? key, out object? value) => _entries.TryGetValue(Key(key), out value);

    /// <summary>Remove a mapping and return whether it existed.</summary>
    public bool Remove(object? key) => _entries.Remove(Key(key));

    /// <summary>Remove all mappings.</summary>
    public void Clear() => _entries.Clear();

    /// <summary>Enumerate mappings in insertion order.</summary>
    public IEnumerator<KeyValuePair<object?, object?>> GetEnumerator()
    {
        foreach (var (key, value) in _entries)
        {
            yield return new(key.Value, value);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Decode all keys before materializing any values. This avoids constructing models
    // for a malformed map or silently discarding an earlier mapping on a duplicate.
    internal void Reserve(object? key)
    {
        if (!_entries.TryAdd(Key(key), null))
        {
            throw new InvalidDataException("Duplicate key in POF map.");
        }
    }

    internal void SetValueAt(int index, object? value) => _entries.SetAt(index, value);

    // The wrapper makes null a legal key. .NET already compares boxed scalar types
    // and NaNs as Java does, but equates positive and negative zero.
    private readonly record struct ScalarKey(object? Value, bool NegativeZero);

    private static ScalarKey Key(object? key) => key switch
    {
        null or bool or byte or char or short or int or long or string => new(key, false),
        float single => new(single, BitConverter.SingleToInt32Bits(single) == int.MinValue),
        double number => new(number, BitConverter.DoubleToInt64Bits(number) == long.MinValue),
        _ => throw new NotSupportedException($"Unsupported POF map key type {key.GetType()}.")
    };
}
