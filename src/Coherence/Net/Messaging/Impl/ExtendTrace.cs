/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System;
using System.Collections;
using System.Diagnostics;

using Tangosol.IO.Pof;
using Tangosol.Net.Messaging.Impl.CacheService;
using Tangosol.Net.Messaging.Impl.NamedCache;

namespace Tangosol.Net.Messaging.Impl;

/// <summary>W3C trace context carried by Extend messages. No exporter or SDK is required.</summary>
internal sealed class ExtendTrace(ActivityContext context)
{
    internal ActivityContext Context { get; } = context;

    // These are trailing POF properties, not a common request header. A partial
    // response already uses property 6 for its continuation cookie. AggregateFilterRequest
    // handles its own field before any subclass writes additional properties.
    internal static int Property(IMessage message) => message switch
    {
        CacheServiceRequest { ImplVersion: >= 2 } => 2,
        CacheServiceResponse { ImplVersion: >= 2 } => 6,
        Message { ImplVersion: < 12 } => -1,
        NoStorageMembers => 0,
        SizeRequest or ReadyRequest => 1,
        ClearRequest or ContainsAllRequest or ContainsKeyRequest or ContainsValueRequest
            or GetAllRequest or GetRequest or PutAllRequest or RemoveAllRequest or UnlockRequest => 2,
        AggregateAllRequest or InvokeAllRequest or InvokeRequest or LockRequest or RemoveRequest => 3,
        InvokeFilterRequest => 4,
        IndexRequest or PutRequest or QueryRequest => 5,
        ListenerKeyRequest or NamedCacheResponse => 6,
        ListenerFilterRequest => 7,
        NamedCachePartialResponse => 9,
        CacheEvent => 10,
        _ => -1
    };

    internal static void Write(IPofWriter writer, int index)
    {
        if (index < 0 || Activity.Current is not { IdFormat: ActivityIdFormat.W3C, Id: string parent } activity)
        {
            return;
        }

        var carrier = new Hashtable { ["traceparent"] = parent };
        if (!string.IsNullOrEmpty(activity.TraceStateString))
        {
            carrier["tracestate"] = activity.TraceStateString;
        }
        writer.WriteDictionary(index, carrier);
    }

    internal static void Read(Message message, IPofReader reader, int index)
    {
        if (index < 0)
        {
            return;
        }

        var carrier = reader.ReadDictionary(index, null);
        if (carrier?["traceparent"] is string parent
            && ActivityContext.TryParse(parent, carrier["tracestate"] as string, true, out var remote))
        {
            message.Trace = new ExtendTrace(remote);
        }
    }

    // A reused receiver or event dispatcher thread can have inherited an unrelated
    // Activity. Isolate each notification, including untraced ones, and restore on failure.
    internal readonly struct EventScope : IDisposable
    {
        private readonly Activity _previous;
        private readonly Activity _activity;

        internal EventScope(ActivityContext parent, string operation)
        {
            _previous = Activity.Current;
            Activity.Current = null;
            if (parent != default)
            {
                _activity = new Activity(operation)
                    .SetIdFormat(ActivityIdFormat.W3C)
                    .SetParentId(parent.TraceId, parent.SpanId, parent.TraceFlags);
                _activity.TraceStateString = parent.TraceState;
                _activity.Start();
            }
        }

        public void Dispose()
        {
            _activity?.Dispose();
            Activity.Current = _previous;
        }
    }
}
