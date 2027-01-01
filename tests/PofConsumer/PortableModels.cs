/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Pof;

namespace Oracle.Coherence.Tests.PofConsumer;

internal static class PortableModels
{
    // The two models intentionally use separate registries. The parcel contains an
    // unregistered Entry as a future field and a whole unknown Tracked level.
    internal static void Edit(string input, string output, PofStringEncoding encoding)
    {
        var flat = PofContext.CreateBuilder().WithStringEncoding(encoding).Register<Entry>(7100, 1).Build();
        var nested = PofContext.CreateBuilder().WithStringEncoding(encoding).RegisterPortableType<Parcel>().Build();

        byte[][] original = File.ReadAllLines(input).Select(Convert.FromHexString).ToArray();
        var entry = Read<Entry>(flat, original[0]);
        var parcel = Read<Parcel>(nested, original[1]);
        if (entry.Revision != 0 || entry.Label != "original" || entry.Amount != 12L
            || entry.Grade != '\uffff' || !float.IsNaN(entry.Quantity) || entry.Mask != 255
            || BitConverter.DoubleToInt64Bits(entry.Rate) != BitConverter.DoubleToInt64Bits(-0.25)
            || entry.Evolution.GetDataVersion(7100) != 4 || parcel.Name != "original" || parcel.Weight != 12
            || parcel.Evolution.GetDataVersion(7101) != 3 || parcel.Evolution.GetDataVersion(7102) != 4
            || parcel.Evolution.GetDataVersion(7103) != 5)
        {
            throw new InvalidDataException("Unexpected Java model values or versions.");
        }

        entry.Label = parcel.Name = "updated";
        entry.Amount = 9_000_000_001L;
        entry.Grade = '新';
        entry.Quantity = 1.125f;
        entry.Rate = double.PositiveInfinity;
        entry.Mask = 128;
        parcel.Weight = 29;
        File.WriteAllLines(output, [
            Convert.ToHexString(PofBinary.Wrap(flat.Serialize(entry))),
            Convert.ToHexString(PofBinary.Wrap(nested.Serialize(parcel)))
        ]);
    }

    private static T Read<T>(PofContext context, byte[] binary) where T : class
    {
        var raw = PofBinary.Unwrap(binary, out _);
        var model = context.Deserialize<T>(raw) ?? throw new InvalidDataException("Missing model.");
        if (!raw.SequenceEqual(context.Serialize(model)))
        {
            throw new InvalidDataException($"Unedited {typeof(T)} did not reproduce Java bytes.");
        }
        return model;
    }

    private sealed class Entry : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public int Revision { get; set; }
        public string? Label { get; set; }
        public long Amount { get; set; }
        public char Grade { get; set; }
        public float Quantity { get; set; }
        public double Rate { get; set; }
        public byte Mask { get; set; }

        public void ReadExternal(IPofReader reader)
        {
            Revision = reader.ReadInt32(0);
            Label = reader.ReadString(1);
            Amount = reader.ReadInt64(3);
            Grade = reader.ReadChar(5);
            Quantity = reader.ReadSingle(6);
            Rate = reader.ReadDouble(7);
            Mask = reader.ReadByte(8);
        }

        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteInt32(0, Revision);
            writer.WriteString(1, Label);
            writer.WriteInt64(3, Amount);
            writer.WriteChar(5, Grade);
            writer.WriteSingle(6, Quantity);
            writer.WriteDouble(7, Rate);
            writer.WriteByte(8, Mask);
        }
    }

    [PortableType(7101, 1)]
    private class Asset : IEvolvablePortableObject
    {
        public PofEvolution Evolution { get; } = new();
        public string? Name { get; set; }

        public virtual void ReadExternal(IPofReader reader) => Name = reader.ReadString(0);
        public virtual void WriteExternal(IPofWriter writer) => writer.WriteString(0, Name);
    }

    [PortableType(7103, 2)]
    private sealed class Parcel : Asset
    {
        public int Weight { get; set; }

        public override void ReadExternal(IPofReader reader)
        {
            if (reader.UserTypeId == 7103)
            {
                Weight = reader.ReadInt32(0);
            }
            else
            {
                base.ReadExternal(reader);
            }
        }

        public override void WriteExternal(IPofWriter writer)
        {
            if (writer.UserTypeId == 7103)
            {
                writer.WriteInt32(0, Weight);
            }
            else
            {
                base.WriteExternal(writer);
            }
        }
    }
}
