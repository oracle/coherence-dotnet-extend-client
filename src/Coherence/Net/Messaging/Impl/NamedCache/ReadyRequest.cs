/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
namespace Tangosol.Net.Messaging.Impl.NamedCache
{
    /// <summary>Readiness has no payload beyond the inherited request ID.</summary>
    internal sealed class ReadyRequest : NamedCacheRequest
    {
        internal const int MinimumVersion = 11;
        internal const int TYPE_ID = 61;

        public override int TypeId => TYPE_ID;
    }
}
