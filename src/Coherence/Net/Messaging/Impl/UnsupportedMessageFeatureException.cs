/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;

namespace Tangosol.Net.Messaging.Impl
{
    /// <summary>
    /// A feature required by an outgoing message is unavailable on this channel.
    /// The transport can discard the unsent buffer and continue using the channel.
    /// </summary>
    internal sealed class UnsupportedMessageFeatureException : NotSupportedException
    {
        /// <summary>Describe the unsupported feature and the negotiated version.</summary>
        internal UnsupportedMessageFeatureException(string message) : base(message)
        {}
    }
}
