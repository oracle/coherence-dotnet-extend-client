/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Client.Processing;
using Oracle.Coherence.Client.Query;
using Oracle.Coherence.Client.Serialization;
using Oracle.Coherence.Pof;

namespace GrpcInterop;

/// <summary>Check the shared fragment codec against Java, including failures the live proxy cannot produce.</summary>
internal static class FragmentFrames
{
    // Reproduce with FragmentVectors.java typed. The second property is null.
    private const string Agent = "159b01000094010040019a01000057019f010000830300005502800300004e046369747940"
        + "800300004e0573746174654040404040";
    private const string Header = "155701890400005c4e02";
    private const string City = "04636974794e06426f73746f6e";
    private const string State = "057374617465";
    private const string Reply = Header + City + State + "6440";

    internal static void Verify()
    {
        var projection = Processors.Fragment(
            Extractors.Property<object, string>("city"), Extractors.Property<object, string?>("state"));
        var processor = projection.Definition;
        var bytes = PofBinary.Wrap(CacheControls.Processor(processor));
        if (!bytes.SequenceEqual(Convert.FromHexString(Agent)))
        {
            throw new InvalidDataException("Fragment processor differs from Java.");
        }
        var read = processor.Decoder ?? throw new InvalidDataException("Missing fragment reader.");
        var reply = Convert.FromHexString(Reply);
        if (read(reply, false) is not object[] { Length: 1 } row || row[0] is not ("Boston", null)
            || read(Convert.FromHexString("1564"), false) != null)
        {
            throw new InvalidDataException("A valid Java fragment or missing mapping could not be read.");
        }

        for (int size = 0; size < reply.Length; size++)
        {
            Reject(read, reply.AsSpan(0, size));
        }
        foreach (int offset in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 23, reply.Length - 1 })
        {
            byte[] damaged = (byte[])reply.Clone();
            damaged[offset] ^= 1;
            Reject(read, damaged);
        }
        Reject(read, Convert.FromHexString(Reply + "64"));                 // trailing value
        Reject(read, Convert.FromHexString(Header + City + "40"));          // missing second field
        Reject(read, Convert.FromHexString(Header + City + City + "40"));   // duplicate name
        Reject(read, Convert.FromHexString(Header + City + "01786440"));    // unexpected name
        Reject(read, Convert.FromHexString("155701" + Reply[2..^2]), batch: true); // incomplete batch
        Reject(read, reply, batch: true);                                  // missing outer composite
        Reject(read, Convert.FromHexString("155701" + Reply[2..]), batch: false);
        VerifyWidths();
        Console.WriteLine("Verified Java fragment bytes and rejected malformed processor replies.");
    }

    private static void VerifyWidths()
    {
        var projection = Processors.Fragment(
            Extractors.Property<object, string>("city"), Extractors.Property<object, long>("state"));
        var read = projection.Definition.Decoder ?? throw new InvalidDataException("Missing fragment reader.");
        var batch = Convert.FromHexString("155701" + Header[2..] + City + State + "420140");
        if (read(batch, true) is not object[] { Length: 1 } outer
            || outer[0] is not object[] { Length: 1 } row || row[0] is not ("Boston", 1L))
        {
            throw new InvalidDataException("A valid typed batch lost its field width.");
        }
        foreach (var value in new[] { "4101", "4e0131", "64" }) // int, string, null
        {
            var wrong = Convert.FromHexString(Header + City + State + value + "40");
            try
            {
                read(wrong, false);
                throw new InvalidDataException("A mismatched scalar field was accepted.");
            }
            catch (InvalidCastException)
            {
                // Fields must have the exact requested type.
            }
        }
    }

    private static void Reject(ProcessorDecoder read, ReadOnlySpan<byte> payload, bool batch = false)
    {
        try
        {
            read(payload, batch);
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or NotSupportedException)
        {
            return;
        }
        throw new InvalidDataException($"Accepted a malformed fragment response of {payload.Length} bytes.");
    }
}
