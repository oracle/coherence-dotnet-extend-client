/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Pof;

/// <summary>Remove only consumed properties. Unread indexes, including gaps, survive editing.</summary>
internal sealed class PropertyReader(PofContext context, PofProperties properties, int depth,
    List<IPortableObject>? references) : IPofReader
{
    private int _lastIndex = -1;

    public int UserTypeId => properties.TypeId;
    public int VersionId => properties.Version;

    public bool HasProperty(int index)
    {
        ValidateIndex(index);
        return properties.Fields.ContainsKey(index);
    }

    public object? ReadObject(int index)
    {
        ValidateIndex(index);
        _lastIndex = index;
        if (!properties.Fields.TryGetValue(index, out var raw))
        {
            return null;
        }
        var value = context.ReadValue(raw, depth + 1, references);
        properties.Fields.Remove(index);
        return value;
    }

    public bool ReadBoolean(int index) => ReadObject(index) switch
    {
        null => false,
        bool flag => flag,
        _ => throw Mismatch(index, "boolean")
    };

    public byte ReadByte(int index) => ReadObject(index) switch
    {
        null => 0,
        byte octet => octet,
        -1 => byte.MaxValue,
        int n and >= 0 and <= 22 => (byte)n,
        _ => throw Mismatch(index, "octet")
    };

    public char ReadChar(int index) => ReadObject(index) switch
    {
        null => default,
        char unit => unit,
        -1 => char.MaxValue,
        int n and >= 0 and <= 22 => (char)n,
        _ => throw Mismatch(index, "character")
    };

    public float ReadSingle(int index) => ReadObject(index) switch
    {
        null => 0,
        float n => n,
        double n when !double.IsFinite(n) => (float)n,
        int n and >= -1 and <= 22 => n,
        _ => throw Mismatch(index, "Single")
    };

    public double ReadDouble(int index) => ReadObject(index) switch
    {
        null => 0,
        float n => n,
        double n => n,
        int n and >= -1 and <= 22 => n,
        _ => throw Mismatch(index, "Double")
    };

    public short ReadInt16(int index) => ReadObject(index) switch
    {
        null => 0,
        short n => n,
        int n and >= -1 and <= 22 => (short)n,
        _ => throw Mismatch(index, "Int16")
    };

    public int ReadInt32(int index) => ReadObject(index) switch
    {
        null => 0,
        int n => n,
        short n => n,
        _ => throw Mismatch(index, "Int32")
    };

    public long ReadInt64(int index) => ReadObject(index) switch
    {
        null => 0,
        long n => n,
        int n => n,
        short n => n,
        _ => throw Mismatch(index, "Int64")
    };

    public string? ReadString(int index) => ReadObject(index) switch
    {
        null => null,
        string text => text,
        _ => throw Mismatch(index, "string")
    };

    private void ValidateIndex(int index)
    {
        if (index <= _lastIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Read properties in increasing index order.");
        }
    }

    private InvalidDataException Mismatch(int index, string expected) =>
        new($"POF type {UserTypeId} property {index} expected {expected}.");
}
