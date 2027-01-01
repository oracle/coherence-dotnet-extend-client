/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.io.AbstractEvolvable;
import com.tangosol.io.pof.EvolvablePortableObject;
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
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/** Verify non-uniform POF maps in Java's encounter order on every CE line. */
public final class PofMaps {
    public static class Entry implements PortableObject {
        String label;
        Map<Object, Object> fields = new LinkedHashMap<>();
        Entry selected;

        public void writeExternal(PofWriter out) throws IOException {
            out.writeString(0, label);
            out.writeMap(1, fields);
            out.writeObject(2, selected);
        }

        public void readExternal(PofReader in) throws IOException {
            label = in.readString(0);
            fields = in.readMap(1, new LinkedHashMap<>());
            selected = in.readObject(2);
        }
    }

    /** The older .NET schema does not know property 1 or its model key. */
    public static class Future extends AbstractEvolvable implements EvolvablePortableObject {
        String label;
        Map<Entry, String> extra = new LinkedHashMap<>();
        int count;

        public int getImplVersion() {
            return 4;
        }

        public void writeExternal(PofWriter out) throws IOException {
            out.writeString(0, label);
            out.writeMap(1, extra);
            out.writeInt(2, count);
        }

        public void readExternal(PofReader in) throws IOException {
            label = in.readString(0);
            extra = in.readMap(1, new LinkedHashMap<>());
            count = in.readInt(2);
        }
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static SimplePofContext context(boolean references) {
        var context = new SimplePofContext();
        context.setReferenceEnabled(references);
        context.registerUserType(7400, Entry.class, new PortableObjectSerializer(7400));
        context.registerUserType(7401, Future.class, new PortableObjectSerializer(7401));
        return context;
    }

    private static Map<Object, Object> metadata() {
        var values = new LinkedHashMap<Object, Object>();
        values.put(null, "source");
        values.put("stored-null", null);
        values.put((byte) 1, "byte");
        values.put((short) 1, "short");
        values.put(1, "int");
        values.put(1L, "long");
        values.put(true, "boolean");
        values.put('A', "character");
        values.put(0.0f, "float+");
        values.put(-0.0f, "float-");
        values.put(0.0, "double+");
        values.put(-0.0, "double-");
        values.put(Float.NaN, "float NaN");
        values.put(Double.NaN, "double NaN");
        values.put("nested", Arrays.asList(null, Map.of("text", "a\0b🌍")));
        return values;
    }

    private static Map<Object, Object> graph() {
        var parent = new Entry();
        var child = new Entry();
        parent.label = "parent";
        child.label = "child";
        parent.fields.put("first", child);
        parent.fields.put("array", new Object[] {child, parent, null});
        parent.selected = child;
        child.fields.put(null, parent);
        child.fields.put("self", child);
        var graph = new LinkedHashMap<Object, Object>();
        graph.put("root", parent);
        graph.put("alias", child);
        graph.put("links", parent.fields);
        return graph;
    }

    private static String encode(SimplePofContext context, Object value) {
        return HexFormat.of().formatHex(ExternalizableHelper.toBinary(value, context).toByteArray());
    }

    private static <T> T decode(SimplePofContext context, String hex) {
        return ExternalizableHelper.fromBinary(new Binary(HexFormat.of().parseHex(hex)), context);
    }

    static void write(Path path) throws IOException {
        var context = context(true);
        var future = new Future();
        future.label = "before";
        future.count = 3;
        var key = new Entry();
        key.label = "unknown";
        future.extra.put(key, "preserved");
        Files.write(path, List.of(
                encode(context, new LinkedHashMap<>()),
                encode(context, metadata()),
                encode(context, graph()),
                encode(context(false), future)));
    }

    static void verify(Path path) throws IOException {
        var records = Files.readAllLines(path);
        var context = context(true);
        if (records.size() != 4 || !Map.of().equals(decode(context, records.get(0)))) {
            throw new AssertionError("Incorrect empty POF map");
        }
        var expected = metadata();
        expected.put(null, "edited");
        expected.put("added", 999L);
        if (!expected.equals(decode(context, records.get(1)))) {
            throw new AssertionError("Lost a null, nested value or scalar key distinction");
        }
        checkIdentity(decode(context, records.get(2)));
        Future future = decode(context(false), records.get(3));
        if (!"after".equals(future.label) || future.count != 29 || future.getDataVersion() != 4
                || future.extra.size() != 1 || !"unknown".equals(future.extra.keySet().iterator().next().label)
                || !future.extra.containsValue("preserved")) {
            throw new AssertionError("Lost a future map or an edit");
        }
        System.out.println("Java verified map keys, nulls, nested model references and retained future data.");
    }

    private static void checkIdentity(Map<?, ?> graph) {
        var parent = (Entry) graph.get("root");
        var child = (Entry) graph.get("alias");
        var links = (Map<?, ?>) graph.get("links");
        var array = (Object[]) parent.fields.get("array");
        if (!"edited".equals(child.label) || child != parent.fields.get("first") || child != parent.selected
                || array[0] != child || array[1] != parent || array[2] != null
                || child.fields.get(null) != parent || child.fields.get("self") != child
                || links == parent.fields || links.get("first") != child) {
            throw new AssertionError("Incorrect map reference scope or container identity");
        }
    }
}
