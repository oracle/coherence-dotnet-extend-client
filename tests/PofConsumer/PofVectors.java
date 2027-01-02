/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.io.pof.SimplePofContext;
import com.tangosol.util.Binary;
import com.tangosol.util.ExternalizableHelper;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HexFormat;
import java.util.Objects;

/** Produce cache binaries with the resolved Java serializer and verify .NET output. */
public final class PofVectors {
    public static void main(String[] args) throws Exception {
        var serializer = new SimplePofContext();
        var hex = HexFormat.of();
        Object[] values = {null, true, false, (byte) 127, (short) -1, 1, 0L, -12345, Integer.MIN_VALUE,
                Integer.MAX_VALUE, Long.MIN_VALUE, Long.MAX_VALUE, '\0', 'é', '\ud800', '\uffff',
                0.125f, -0.0f, Float.NaN, Float.NEGATIVE_INFINITY, 0.125, -0.0, Double.NaN, Double.POSITIVE_INFINITY,
                "", "coherence", "a\0b🌍"};
        if (args[0].equals("write")) {
            var vectors = new ArrayList<String>();
            for (Object value : values) {
                var binary = ExternalizableHelper.toBinary(value, serializer);
                var key = ExternalizableHelper.decorateBinary(binary, -12345);
                vectors.add(hex.formatHex(key.toByteArray()));
            }
            Files.write(Path.of(args[1]), vectors);
            PofModels.write(Path.of(args[1] + ".models"));
            PofReferences.write(Path.of(args[1] + ".refs"));
            PofSequences.write(Path.of(args[1] + ".sequences"));
            PofMaps.write(Path.of(args[1] + ".maps"));
        } else {
            for (int i = 1; i < args.length; i++) {
                var vectors = Files.readAllLines(Path.of(args[i]));
                if (vectors.size() != values.length) {
                    throw new AssertionError("Unexpected .NET vector count");
                }
                for (int j = 0; j < values.length; j++) {
                    var key = new Binary(hex.parseHex(vectors.get(j)));
                    Object result = ExternalizableHelper.fromBinary(key, serializer);
                    if (!Objects.equals(result, values[j])) {
                        throw new AssertionError("Unexpected .NET value at " + j);
                    }
                }
                PofModels.verify(Path.of(args[i] + ".models"));
                PofReferences.verify(Path.of(args[i] + ".refs"));
                PofSequences.verify(Path.of(args[i] + ".sequences"));
                PofMaps.verify(Path.of(args[i] + ".maps"));
                System.out.println("Java verified " + values.length + " .NET vectors from " + args[i]);
            }
        }
    }
}
