/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.io.pof.PofReader;
import com.tangosol.io.pof.PofWriter;
import com.tangosol.io.pof.PortableObject;
import com.tangosol.io.pof.PortableObjectSerializer;
import com.tangosol.io.pof.SimplePofContext;
import com.tangosol.util.Binary;
import com.tangosol.util.ExternalizableHelper;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.HexFormat;
import java.util.List;

/** Java's non-uniform containers hold typed values and share model identities. */
public final class PofSequences {
    public static class Entry implements PortableObject {
        String label;
        Object[] data;
        List<?> links;

        public void writeExternal(PofWriter out) throws IOException {
            out.writeString(0, label);
            out.writeObjectArray(1, data);
            out.writeCollection(2, links);
        }

        public void readExternal(PofReader in) throws IOException {
            label = in.readString(0);
            data = in.readObject(1);
            links = in.readObject(2);
        }
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static SimplePofContext context() {
        var context = new SimplePofContext();
        context.registerUserType(7300, Entry.class, new PortableObjectSerializer(7300));
        context.setReferenceEnabled(true);
        return context;
    }

    private static String encode(SimplePofContext context, Object value) {
        return HexFormat.of().formatHex(ExternalizableHelper.toBinary(value, context).toByteArray());
    }

    private static Object decode(SimplePofContext context, String hex) {
        return ExternalizableHelper.fromBinary(new Binary(HexFormat.of().parseHex(hex)), context);
    }

    static void write(Path path) throws IOException {
        var context = context();
        var item = new Entry();
        item.label = "source";
        item.data = new Object[] {item, null, 42L};
        item.links = Arrays.asList(item, item.data);
        Files.write(path, List.of(
                encode(context, new Object[] {null}),
                encode(context, new Object[] {null, true, 1, 0L, new Object[0], "a\0b🌍"}),
                encode(context, Arrays.asList("list", null, List.of(), new Object[] {1, false})),
                encode(context, new Object[] {item, Arrays.asList(item, null), item}),
                encode(context, Arrays.asList(item, new Object[] {item}, item))));
    }

    static void verify(Path path) throws IOException {
        var records = Files.readAllLines(path);
        var context = context();
        if (records.size() != 5
                || !Arrays.deepEquals((Object[]) decode(context, records.get(0)), new Object[] {null})
                || !Arrays.deepEquals((Object[]) decode(context, records.get(1)),
                                      new Object[] {null, true, 1, 0L, new Object[0], "a\0b🌍"})) {
            throw new AssertionError("Incorrect object array or scalar width");
        }
        var list = (List<?>) decode(context, records.get(2));
        if (!Arrays.deepEquals(list.toArray(), new Object[] {"list", null, List.of(), new Object[] {1, false}})) {
            throw new AssertionError("Incorrect nested collection");
        }
        var array = (Object[]) decode(context, records.get(3));
        checkIdentity((Entry) array[0], ((List<?>) array[1]).get(0), array[2]);
        var items = (List<?>) decode(context, records.get(4));
        checkIdentity((Entry) items.get(0), ((Object[]) items.get(1))[0], items.get(2));
        System.out.println("Java verified object arrays, lists and shared model identity after .NET edits.");
    }

    private static void checkIdentity(Entry item, Object nested, Object alias) {
        var copy = (Object[]) item.links.get(1);
        if (!"edited".equals(item.label) || item != nested || item != alias
                || item != item.data[0] || item.data[1] != null || !Long.valueOf(42L).equals(item.data[2])
                || item != item.links.get(0) || copy == item.data || copy[0] != item) {
            throw new AssertionError("Incorrect model identity or container alias");
        }
    }
}
