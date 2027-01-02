/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#if ASPNET
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Util;
using Tangosol.Web;
using Tangosol.Web.Model;

namespace Oracle.Coherence.Samples.Classic;

/// <summary>Carry the exact monolithic session bytes between three separate client processes.</summary>
internal static class SessionHandoff
{
    internal static async Task RunAsync(string directory, string id, int step)
    {
        var pof = new ConfigurablePofContext(
            "assembly://Coherence.SessionStore/Tangosol.Config/coherence-aspnet-pof-config.xml");
        using INamedCache cache = CacheFactory.GetCache("aspnet-session-storage");
        var key = new SessionKey("handoff", id);
        var bytes = SerializationHelper.ToBinary(key, pof);
        var keyFile = Path.Combine(directory, "key.pof");
        if (step == 0)
        {
            File.WriteAllBytes(keyFile, bytes.ToByteArray());
        }
        else
        {
            var previous = new Binary(File.ReadAllBytes(keyFile));
            if (!previous.Equals(bytes))
            {
                throw new InvalidDataException("Session key encoding changed.");
            }
            var attributes = new Binary(File.ReadAllBytes(Path.Combine(directory, $"{step}.pof")));
            cache[SerializationHelper.FromBinary(previous, pof)] = SerializationHelper.FromBinary(attributes, pof);
        }

        var timeout = TimeSpan.FromMinutes(5);
        var session = new MonolithicSession(cache, "handoff", id, timeout, timeout, () => true, step == 0);
        await session.LoadAsync();
        if (step == 0)
        {
            session.Set("stable", [9, 0, 7, 255]);
        }
        else if (!session.TryGetValue("cart", out var cart) ||
                 !cart.AsSpan().SequenceEqual(new byte[] { 0, (byte)step, 255 }) ||
                 !session.TryGetValue("stable", out var stable) ||
                 !stable.AsSpan().SequenceEqual(new byte[] { 9, 0, 7, 255 }))
        {
            throw new InvalidDataException($"Lost a session attribute on step {step}.");
        }

        session.Set("cart", [0, (byte)(step + 1), 255]);
        await session.CommitAsync();
        var next = SerializationHelper.ToBinary(cache[key], pof);
        File.WriteAllBytes(Path.Combine(directory, $"{step + 1}.pof"), next.ToByteArray());
        Console.WriteLine($"Monolithic session handoff {step} passed on {Environment.Version}.");
    }
}
#endif
