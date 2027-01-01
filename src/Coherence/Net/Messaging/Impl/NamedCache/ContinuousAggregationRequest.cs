/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using Tangosol.IO.Pof;

namespace Tangosol.Net.Messaging.Impl.NamedCache
{
    /// <summary>NamedCache v13 operations on a shared aggregation definition.</summary>
    internal sealed class ContinuousAggregationRequest : AggregateFilterRequest
    {
        internal const int MinimumVersion = 13;
        internal new const int TYPE_ID = 62;

        internal enum OperationCode
        {
            Register = 1,
            Remove = 2,
            Query = 3
        }

        internal OperationCode Operation { get; set; }
        public override int TypeId => TYPE_ID;

        public override void ReadExternal(IPofReader reader)
        {
            base.ReadExternal(reader);
            Operation = (OperationCode)reader.ReadInt32(4);
        }

        public override void WriteExternal(IPofWriter writer)
        {
            // The inherited request owns the filter, aggregator and trace fields.
            base.WriteExternal(writer);
            writer.WriteInt32(4, (int)Operation);
        }
    }
}
