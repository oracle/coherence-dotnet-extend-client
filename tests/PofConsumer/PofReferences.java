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
import java.util.HexFormat;
import java.util.List;
import java.util.Objects;

/** Reference identity is scoped to each serialization of a non-evolvable graph. */
public final class PofReferences {
    public static class Graph implements PortableObject {
        Node first;
        Node alias;
        Node distinct;

        public void writeExternal(PofWriter out) throws IOException {
            out.writeObject(0, first);
            out.writeObject(1, alias);
            out.writeObject(2, distinct);
        }

        public void readExternal(PofReader in) throws IOException {
            first = in.readObject(0);
            alias = in.readObject(1);
            distinct = in.readObject(2);
        }
    }

    public static class Node implements PortableObject {
        String label;
        Node next;
        Graph parent;

        public void writeExternal(PofWriter out) throws IOException {
            out.writeString(0, label);
            out.writeObject(1, next);
            out.writeObject(2, parent);
        }

        public void readExternal(PofReader in) throws IOException {
            label = in.readString(0);
            next = in.readObject(1);
            parent = in.readObject(2);
        }

        public boolean equals(Object other) {
            return other instanceof Node node && Objects.equals(label, node.label);
        }

        public int hashCode() {
            return Objects.hashCode(label);
        }
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static SimplePofContext context() {
        var context = new SimplePofContext();
        context.setReferenceEnabled(true);
        context.registerUserType(7200, Graph.class, new PortableObjectSerializer(7200));
        context.registerUserType(7201, Node.class, new PortableObjectSerializer(7201));
        return context;
    }

    private static Graph create(boolean cyclic) {
        var graph = new Graph();
        graph.alias = graph.first = new Node();
        graph.distinct = new Node();
        graph.first.label = graph.distinct.label = "same";
        graph.distinct.next = graph.first;
        if (cyclic) {
            graph.first.next = graph.first;
            graph.first.parent = graph.distinct.parent = graph;
        }
        return graph;
    }

    static void write(Path path) throws IOException {
        var context = context();
        var hex = HexFormat.of();
        Files.write(path, List.of(
                hex.formatHex(ExternalizableHelper.toBinary(create(false), context).toByteArray()),
                hex.formatHex(ExternalizableHelper.toBinary(create(true), context).toByteArray())));
    }

    static void verify(Path path) throws IOException {
        var values = Files.readAllLines(path);
        var context = context();
        if (values.size() != 2) {
            throw new AssertionError("Expected shared and cyclic POF graphs.");
        }
        for (int i = 0; i < values.size(); i++) {
            var binary = new Binary(HexFormat.of().parseHex(values.get(i)));
            Graph graph = ExternalizableHelper.fromBinary(binary, context);
            boolean cyclic = i == 1;
            if (graph.first == null || graph.distinct == null || graph.first == graph.distinct
                    || graph.alias != graph.first || graph.distinct.next != graph.first
                    || graph.first.next != (cyclic ? graph.first : null)
                    || graph.first.parent != (cyclic ? graph : null)
                    || graph.distinct.parent != (cyclic ? graph : null)
                    || !"edited".equals(graph.first.label) || !"same".equals(graph.distinct.label)) {
                throw new AssertionError("Incorrect .NET POF graph identity or edits at " + i);
            }
        }
        System.out.println("Java verified shared references, distinct equal objects and cycles after .NET edits.");
    }
}
