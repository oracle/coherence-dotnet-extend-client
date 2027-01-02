/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Pof;

/// <summary>A model that reads and writes indexed POF properties in increasing index order.</summary>
public interface IPortableObject
{
    /// <summary>Populate this instance from the current type's properties.</summary>
    void ReadExternal(IPofReader reader);

    /// <summary>Write the current type's properties, using the same indexes as the reader.</summary>
    void WriteExternal(IPofWriter writer);
}

/// <summary>A model that retains unread data through a read, edit and write.</summary>
public interface IEvolvablePortableObject : IPortableObject
{
    /// <summary>One permanent instance per model, shared by its entire inheritance chain.</summary>
    PofEvolution Evolution { get; }
}

/// <summary>Incoming versions and opaque future properties retained by an evolvable model.</summary>
public sealed class PofEvolution
{
    /// <summary>Return a level's incoming version, or null for a new instance or absent level.</summary>
    /// <remarks>For a flat object, use its registration ID. A portable hierarchy has one version per type ID.</remarks>
    public int? GetDataVersion(int typeId) => State?.Levels.GetValueOrDefault(typeId)?.Version;

    internal ModelState? State { get; private set; }

    internal void Attach(ModelState state)
    {
        if (State != null)
        {
            throw new InvalidOperationException("Each portable object must own a separate PofEvolution instance.");
        }
        State = state;
    }
}

/// <summary>Describe one nested level of a model using Java's PortableTypeSerializer format.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PortableTypeAttribute : Attribute
{
    /// <summary>Declare the Java type identifier and the version implemented by this level.</summary>
    public PortableTypeAttribute(int typeId, int version = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(typeId);
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        Id = typeId;
        Version = version;
    }

    /// <summary>The property index and nested user type identifier for this level.</summary>
    public int Id { get; }

    /// <summary>The version this model implements for the declaring class.</summary>
    public int Version { get; }
}

/// <summary>Read one user type or hierarchy level. Missing and null primitive properties read as defaults.</summary>
public interface IPofReader
{
    /// <summary>The current type or hierarchy level's identifier.</summary>
    int UserTypeId { get; }

    /// <summary>The version found on the wire for this type or level.</summary>
    int VersionId { get; }

    /// <summary>Check an unread index without consuming it. An explicit null counts as present.</summary>
    bool HasProperty(int index);

    /// <summary>Read a boolean.</summary>
    bool ReadBoolean(int index);

    /// <summary>Read an octet, preserving all eight bits.</summary>
    byte ReadByte(int index);

    /// <summary>Read a UTF-16 code unit.</summary>
    char ReadChar(int index);

    /// <summary>Read a single-precision number.</summary>
    float ReadSingle(int index);

    /// <summary>Read a double-precision number.</summary>
    double ReadDouble(int index);

    /// <summary>Read a signed 16-bit integer.</summary>
    short ReadInt16(int index);

    /// <summary>Read a signed 32-bit integer.</summary>
    int ReadInt32(int index);

    /// <summary>Read a signed 64-bit integer.</summary>
    long ReadInt64(int index);

    /// <summary>Read a string, or null for a missing or null property.</summary>
    string? ReadString(int index);

    /// <summary>Read a scalar, object array, list, map or registered model, or null for a missing or null property.</summary>
    object? ReadObject(int index);
}

/// <summary>Write one user type or hierarchy level, in increasing property index order.</summary>
public interface IPofWriter
{
    /// <summary>The current type or hierarchy level's identifier.</summary>
    int UserTypeId { get; }

    /// <summary>Write a boolean using Java primitive encoding.</summary>
    void WriteBoolean(int index, bool value);

    /// <summary>Write an octet, preserving all eight bits.</summary>
    void WriteByte(int index, byte value);

    /// <summary>Write a UTF-16 code unit.</summary>
    void WriteChar(int index, char value);

    /// <summary>Write a single-precision number.</summary>
    void WriteSingle(int index, float value);

    /// <summary>Write a double-precision number.</summary>
    void WriteDouble(int index, double value);

    /// <summary>Write a signed 16-bit integer.</summary>
    void WriteInt16(int index, short value);

    /// <summary>Write a signed 32-bit integer.</summary>
    void WriteInt32(int index, int value);

    /// <summary>Write a signed 64-bit integer.</summary>
    void WriteInt64(int index, long value);

    /// <summary>Write a string. Sparse properties may omit a null string.</summary>
    void WriteString(int index, string? value);

    /// <summary>Write a scalar, object array, list, map or registered model with its type, including an explicit null.</summary>
    void WriteObject(int index, object? value);
}
