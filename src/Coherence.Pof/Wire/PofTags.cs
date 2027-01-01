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
    internal const int Boolean = -11;
    internal const int Octet = -12;
    internal const int CharString = -15;
    internal const int False = -33;
    internal const int True = -34;
    internal const int EmptyString = -35;
    internal const int Null = -37;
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
