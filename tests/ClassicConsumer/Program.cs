/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Oracle.Coherence.Samples.Classic;
using Tangosol.IO.Pof;
using Tangosol.Net;
using Tangosol.Util;
using Tangosol.Web;

// Compare actual loaded identities, including version, culture and public key token.
await File.WriteAllLinesAsync("identities.txt", new[]
{
    typeof(INamedCache).Assembly.FullName,
    typeof(CoherenceSessionOptions).Assembly.FullName
});

if (new CoherenceSessionOptions().CacheName != "aspnet-session-storage")
{
    throw new InvalidOperationException("Unexpected session store default.");
}

var pof = new ConfigurablePofContext();
if (pof.GetUserTypeIdentifier(typeof(Order)) != 1001 || pof.GetType(10) != typeof(NullFilter))
{
    throw new InvalidOperationException("Missing application or embedded POF registration.");
}

using INamedCache orders = CacheFactory.GetCache("orders");
orders[42L] = SerializationHelper.ToBinary(new Order { State = "placed" }, pof);
var order = (Order)SerializationHelper.FromBinary((Binary)orders[42L], pof);
if (order.State != "placed")
{
    throw new InvalidOperationException("Classic cache or POF round trip failed.");
}

namespace Oracle.Coherence.Samples.Classic
{
    /// <summary>Application type registered in classic-pof.xml.</summary>
    public class Order : IPortableObject
    {
        public string State { get; set; }

        public void ReadExternal(IPofReader reader) => State = reader.ReadString(0);
        public void WriteExternal(IPofWriter writer) => writer.WriteString(0, State);
    }
}
