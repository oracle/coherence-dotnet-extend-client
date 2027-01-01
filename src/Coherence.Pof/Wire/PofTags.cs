/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Oracle.Coherence.Pof.Wire;

/// <summary>Intrinsic and compact POF tags shared with the classic registry.</summary>
internal static class PofTags
{
    internal const int Int16 = -1;
    internal const int Int32 = -2;
    internal const int Int64 = -3;
    internal const int Int128 = -4;
    internal const int Float32 = -5;
    internal const int Float64 = -6;
    internal const int Float128 = -7;
    internal const int Decimal32 = -8;
    internal const int Decimal64 = -9;
    internal const int Decimal128 = -10;
    internal const int Boolean = -11;
    internal const int Octet = -12;
    internal const int OctetString = -13;
    internal const int Char = -14;
    internal const int CharString = -15;
    internal const int Date = -16;
    internal const int YearMonthInterval = -17;
    internal const int Time = -18;
    internal const int TimeInterval = -19;
    internal const int DateTime = -20;
    internal const int DayTimeInterval = -21;
    internal const int Collection = -22;
    internal const int UniformCollection = -23;
    internal const int Array = -24;
    internal const int UniformArray = -25;
    internal const int SparseArray = -26;
    internal const int UniformSparseArray = -27;
    internal const int Map = -28;
    internal const int UniformKeysMap = -29;
    internal const int UniformMap = -30;
    internal const int Identity = -31;
    internal const int Reference = -32;
    internal const int False = -33;
    internal const int True = -34;
    internal const int EmptyString = -35;
    internal const int Null = -37;
    internal const int PositiveInfinity = -38;
    internal const int NegativeInfinity = -39;
    internal const int NaN = -40;
    internal const int TinyZero = -42;
}

/// <summary>Coherence binary formats outside the POF payload.</summary>
internal static class BinaryFormats
{
    internal const byte IntegerDecoration = 13;
    internal const byte Decorated = 18;
    internal const byte ExtendedDecorated = 19;
    internal const byte External = 21;
}
