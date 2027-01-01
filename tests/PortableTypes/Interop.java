/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

package sample;

import com.tangosol.io.ByteArrayWriteBuffer;
import com.tangosol.io.pof.PortableTypeSerializer;
import com.tangosol.io.pof.SimplePofContext;
import com.tangosol.util.Binary;

import java.nio.file.Files;
import java.nio.file.Path;

/** Write and verify real instrumented Java objects without sharing a codec with .NET. */
public final class Interop {
    public static void main(String[] args) throws Exception {
        var context = new SimplePofContext();
        context.registerUserType(8101, Asset.class, new PortableTypeSerializer<>(8101, Asset.class));
        context.registerUserType(8102, Tracked.class, new PortableTypeSerializer<>(8102, Tracked.class));
        context.registerUserType(8103, Parcel.class, new PortableTypeSerializer<>(8103, Parcel.class));
        context.registerUserType(8104, Destination.class, new PortableTypeSerializer<>(8104, Destination.class));
        var path = Path.of(args[1]);
        if (args[0].equals("write")) {
            var parcel = new Parcel();
            parcel.number = 9000000001L;
            parcel.name = "original";
            parcel.department = "engineering";
            parcel.tracking = "AB-42";
            parcel.weight = 12;
            parcel.insured = true;
            parcel.destination = new Destination("Zürich");
            var buffer = new ByteArrayWriteBuffer(128);
            context.serialize(buffer.getBufferOutput(), parcel);
            Files.write(path, buffer.toByteArray());
        } else {
            var input = new Binary(Files.readAllBytes(path)).getBufferInput();
            var parcel = (Parcel) context.deserialize(input);
            if (parcel.number != 9000000001L || !"updated".equals(parcel.name)
                    || !"engineering".equals(parcel.department) || !"AB-42".equals(parcel.tracking)
                    || parcel.weight != 29 || !parcel.insured || !new Destination("Zürich").equals(parcel.destination)) {
                throw new AssertionError("Lost a known field, newer field or unknown hierarchy level");
            }
            System.out.println("Instrumented Java read the updated .NET parcel with all three levels intact.");
        }
    }
}
