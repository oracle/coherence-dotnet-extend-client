/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof.Wire;

namespace Oracle.Coherence.Pof;

/// <summary>Match Java's sparse primitive encoding, preserving object type and explicit nulls.</summary>
internal sealed class PropertyWriter(PofContext context, PofProperties properties, int depth,
    WriteGraph graph) : IPofWriter
{
    private int _lastIndex = -1;

    public int UserTypeId => properties.TypeId;

    public void WriteBoolean(int index, bool value)
    {
        if (Begin(index))
        {
            if (value)
            {
                WriteCompact(index, PofTags.True);
            }
            return;
        }
        WriteValue(index, value);
    }

    public void WriteByte(int index, byte value) => WriteNumber(index, value, value == byte.MaxValue ? -1 : value);
    public void WriteChar(int index, char value) => WriteNumber(index, value, value == char.MaxValue ? -1 : value);
    public void WriteSingle(int index, float value) => WriteFloatingPoint(index, value, value);
    public void WriteDouble(int index, double value) => WriteFloatingPoint(index, value, value);
    public void WriteInt16(int index, short value) => WriteNumber(index, value, value);
    public void WriteInt32(int index, int value) => WriteNumber(index, value, value);
    public void WriteInt64(int index, long value) => WriteNumber(index, value, value);

    public void WriteString(int index, string? value)
    {
        if (!Begin(index) || value != null)
        {
            WriteValue(index, value);
        }
    }

    public void WriteObject(int index, object? value)
    {
        Begin(index);
        WriteValue(index, value);
    }

    // The first field of a user type always retains its type, even when its value
    // is the default. Subsequent primitive properties can be compressed or omitted.
    private bool Begin(int index)
    {
        if (index <= _lastIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Write properties in increasing index order.");
        }
        if (properties.Fields.ContainsKey(index))
        {
            throw new InvalidOperationException($"Cannot overwrite unread property {index} of type {UserTypeId}.");
        }
        bool compact = _lastIndex >= 0 || properties.Fields.Count > 0 && properties.Fields.First().Key < index;
        _lastIndex = index;
        return compact;
    }

    private void WriteNumber(int index, object value, long number)
    {
        if (Begin(index) && number is >= -1 and <= 22)
        {
            if (number != 0)
            {
                WriteCompact(index, PofTags.TinyZero - (int)number);
            }
            return;
        }
        WriteValue(index, value);
    }

    private void WriteFloatingPoint(int index, object value, double number)
    {
        if (!Begin(index))
        {
            WriteValue(index, value);
            return;
        }
        if (!double.IsFinite(number))
        {
            WriteCompact(index, SpecialFloatTag(number));
            return;
        }
        if (number is >= -1 and <= 22 && double.IsInteger(number))
        {
            // Sparse POF omits both positive and negative zero.
            int compact = (int)number;
            if (compact != 0)
            {
                WriteCompact(index, PofTags.TinyZero - compact);
            }
            return;
        }
        WriteValue(index, value);
    }

    private static int SpecialFloatTag(double number)
    {
        if (double.IsNaN(number))
        {
            return PofTags.NaN;
        }
        return number < 0 ? PofTags.NegativeInfinity : PofTags.PositiveInfinity;
    }

    private void WriteCompact(int index, int tag)
    {
        PofProperties.CheckDepth(depth + 1);
        byte[] bytes = new byte[1];
        PackedInteger.Encode(bytes, tag);
        properties.Fields.Add(index, bytes);
    }

    private void WriteValue(int index, object? value) =>
        properties.Fields.Add(index, context.WriteValue(value, depth + 1, graph));
}
