/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

import com.tangosol.coherence.component.net.extend.Message;
import com.tangosol.coherence.component.net.extend.protocol.CacheServiceProtocol;
import com.tangosol.coherence.component.net.extend.protocol.NamedCacheProtocol;
import com.tangosol.internal.tracing.TracingHelper;
import com.tangosol.io.ByteArrayReadBuffer;
import com.tangosol.io.ByteArrayWriteBuffer;
import com.tangosol.io.pof.PofBufferReader;
import com.tangosol.io.pof.PofBufferWriter;
import com.tangosol.io.pof.SimplePofContext;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Base64;

/** Decode .NET frames using the actual CE message implementations and re-encode them for .NET. */
public class TraceInterop {
    public static void main(String[] args) throws Exception {
        var file = Path.of(args[0]);
        var context = new SimplePofContext();
        var replies = new ArrayList<String>();
        try (var control = TracingHelper.initialize(TracingHelper.defaultDependencies().setSamplingRatio(1.0f))) {
            for (var frame : Files.readAllLines(file)) {
                var parts = frame.split(" ");
                var input = new ByteArrayReadBuffer(Base64.getDecoder().decode(parts[1])).getBufferInput();
                int type = input.readPackedInt();
                int version = input.readPackedInt();
                var protocol = switch (version) {
                    case 2 -> CacheServiceProtocol.getInstance();
                    case 12 -> NamedCacheProtocol.getInstance();
                    default -> throw new AssertionError("Unexpected protocol v" + version);
                };
                var message = (Message) protocol.getMessageFactory(version).createMessage(type);
                var reader = new PofBufferReader.UserTypeReader(input, context, type, version);
                message.readExternal(reader);
                if (reader.readRemainder() != null) {
                    throw new AssertionError("Extra properties in " + message.getClass().getSimpleName());
                }

                var span = message.getTracingSpanContext();
                if ("-".equals(parts[0])) {
                    if (!TracingHelper.isNoop(span)) {
                        throw new AssertionError("Trace leaked to " + message.getClass().getSimpleName());
                    }
                } else {
                    var parent = parts[0].split("-");
                    if (TracingHelper.isNoop(span) || !parent[1].equals(span.getTraceId())
                            || !parent[2].equals(span.getSpanId())) {
                        throw new AssertionError("Incorrect context on " + message.getClass().getName()
                                + " version=" + message.getImplVersion() + " expected=" + parts[0]
                                + " span=" + span + " tracer=" + TracingHelper.getTracer());
                    }
                }

                var output = new ByteArrayWriteBuffer(256);
                var writer = new PofBufferWriter.UserTypeWriter(output.getBufferOutput(), context, type, version);
                message.writeExternal(writer);
                writer.writeRemainder(null);
                replies.add(Base64.getEncoder().encodeToString(output.toByteArray()));
            }
        }
        Files.write(file, replies);
    }
}
