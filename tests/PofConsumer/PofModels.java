/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.io.AbstractEvolvable;
import com.tangosol.io.Evolvable;
import com.tangosol.io.SimpleEvolvable;
import com.tangosol.io.pof.*;
import com.tangosol.util.Binary;
import com.tangosol.util.ExternalizableHelper;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.HexFormat;
import java.util.List;
import java.util.Map;

/** Java models for every CE line, including releases predating PortableTypeGenerator. */
public final class PofModels {
    private static final byte[] BYTES = {0, 0x40, (byte) 0xff, 0x4e};
    private static final Map<String, Integer> META = Map.of("invisible", 42);

    /** The older .NET reader knows all but indexes 2 and 4. Both are intentionally interleaved. */
    public static class Entry extends AbstractEvolvable implements EvolvablePortableObject {
        int revision;
        String label;
        byte[] bytes;
        long amount;
        Map<String, Integer> metadata;
        char grade;
        float quantity;
        double rate;
        byte mask;

        public int getImplVersion() {
            return 4;
        }

        public void writeExternal(PofWriter out) throws IOException {
            out.writeInt(0, revision);
            out.writeString(1, label);
            out.writeByteArray(2, bytes);
            out.writeLong(3, amount);
            out.writeMap(4, metadata);
            out.writeChar(5, grade);
            out.writeFloat(6, quantity);
            out.writeDouble(7, rate);
            out.writeByte(8, mask);
        }

        public void readExternal(PofReader in) throws IOException {
            revision = in.readInt(0);
            label = in.readString(1);
            bytes = in.readByteArray(2);
            amount = in.readLong(3);
            metadata = in.readMap(4, new java.util.HashMap<>());
            grade = in.readChar(5);
            quantity = in.readFloat(6);
            rate = in.readDouble(7);
            mask = in.readByte(8);
        }
    }

    /** The hierarchy uses real nested streams even on CE 14.1.1. */
    public static class Asset implements PortableObject, EvolvableObject {
        private final EvolvableHolder holder = new EvolvableHolder();
        private final SimpleEvolvable level = new SimpleEvolvable(3);
        String name;
        String department;

        public EvolvableHolder getEvolvableHolder() {
            return holder;
        }

        public Evolvable getEvolvable(int id) {
            if (id != 7101) {
                throw new IllegalArgumentException("Unexpected level " + id);
            }
            return level;
        }

        public void writeExternal(PofWriter out) throws IOException {
            out.writeString(0, name);
            out.writeString(1, department);
        }

        public void readExternal(PofReader in) throws IOException {
            name = in.readString(0);
            department = in.readString(1);
        }
    }

    public static class Tracked extends Asset {
        private final SimpleEvolvable level = new SimpleEvolvable(4);
        String tracking;

        public Evolvable getEvolvable(int id) {
            return id == 7102 ? level : super.getEvolvable(id);
        }

        public void writeExternal(PofWriter out) throws IOException {
            if (out.getUserTypeId() == 7102) {
                out.writeString(0, tracking);
            } else {
                super.writeExternal(out);
            }
        }

        public void readExternal(PofReader in) throws IOException {
            if (in.getUserTypeId() == 7102) {
                tracking = in.readString(0);
            } else {
                super.readExternal(in);
            }
        }
    }

    public static class Parcel extends Tracked {
        private final SimpleEvolvable level = new SimpleEvolvable(5);
        int weight;
        Entry details;

        public Evolvable getEvolvable(int id) {
            return id == 7103 ? level : super.getEvolvable(id);
        }

        public void writeExternal(PofWriter out) throws IOException {
            if (out.getUserTypeId() == 7103) {
                out.writeInt(0, weight);
                out.writeObject(1, details);
            } else {
                super.writeExternal(out);
            }
        }

        public void readExternal(PofReader in) throws IOException {
            if (in.getUserTypeId() == 7103) {
                weight = in.readInt(0);
                details = in.readObject(1);
            } else {
                super.readExternal(in);
            }
        }
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static SimplePofContext context() {
        var context = new SimplePofContext();
        context.registerUserType(7100, Entry.class, new PortableObjectSerializer(7100));
        context.registerUserType(7101, Asset.class, new PortableTypeSerializer(7101, Asset.class));
        context.registerUserType(7102, Tracked.class, new PortableTypeSerializer(7102, Tracked.class));
        context.registerUserType(7103, Parcel.class, new PortableTypeSerializer(7103, Parcel.class));
        return context;
    }

    static void write(Path file) throws IOException {
        var entry = new Entry();
        entry.label = "original";
        entry.bytes = BYTES;
        entry.amount = 12L;
        entry.metadata = META;
        entry.grade = '\uffff';
        entry.quantity = Float.NaN;
        entry.rate = -0.25;
        entry.mask = (byte) 255;
        var parcel = new Parcel();
        parcel.name = "original";
        parcel.department = "engineering";
        parcel.tracking = "AB-42";
        parcel.weight = 12;
        parcel.details = entry;
        var context = context();
        var hex = HexFormat.of();
        Files.write(file, List.of(
                hex.formatHex(ExternalizableHelper.toBinary(entry, context).toByteArray()),
                hex.formatHex(ExternalizableHelper.toBinary(parcel, context).toByteArray())));
    }

    static void verify(Path file) throws IOException {
        var values = Files.readAllLines(file);
        var context = context();
        var hex = HexFormat.of();
        Entry entry = ExternalizableHelper.fromBinary(new Binary(hex.parseHex(values.get(0))), context);
        Parcel parcel = ExternalizableHelper.fromBinary(new Binary(hex.parseHex(values.get(1))), context);
        if (entry.getDataVersion() != 4 || entry.revision != 0 || !"updated".equals(entry.label)
                || entry.amount != 9_000_000_001L || !Arrays.equals(BYTES, entry.bytes) || !META.equals(entry.metadata)
                || entry.grade != '新' || entry.quantity != 1.125f || entry.rate != Double.POSITIVE_INFINITY
                || entry.mask != (byte) 128 || !"updated".equals(parcel.name) || !"engineering".equals(parcel.department)
                || !"AB-42".equals(parcel.tracking) || parcel.weight != 29 || parcel.details == null
                || !"original".equals(parcel.details.label) || !META.equals(parcel.details.metadata)
                || parcel.getEvolvable(7101).getDataVersion() != 3
                || parcel.getEvolvable(7102).getDataVersion() != 4
                || parcel.getEvolvable(7103).getDataVersion() != 5) {
            throw new AssertionError("Lost an edit, data version, future field or unknown hierarchy level");
        }
        System.out.println("Java verified the .NET edits to flat and three-level portable models.");
    }
}
