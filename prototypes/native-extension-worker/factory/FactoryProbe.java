// Exact signed profile only. No general APK entry point or filesystem output.
import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;

public final class FactoryProbe {
    private static final Set<String> INVENTORY = Set.of(
            "a", "a0", "a1", "a2", "a3", "a4", "a5", "a6", "b", "b0",
            "b1", "b2", "b3", "b4", "b5", "c", "c0", "c1", "c2", "c3",
            "c4", "c5", "d", "d0", "d1", "d2", "d3", "d4", "d5", "e",
            "e0", "e1", "e2", "e3", "e4", "e5", "eu/kanade/tachiyomi/extension/all/mangadex/MangaDex", "f", "f0", "f1",
            "f2", "f3", "f4", "f5", "g", "g0", "g1", "g2", "g3", "g4",
            "g5", "h", "h0", "h1", "h2", "h3", "h4", "h5", "i", "i0",
            "i1", "i2", "i3", "i4", "i5", "j", "j0", "j1", "j2", "j3",
            "j4", "j5", "k", "k0", "k1", "k2", "k3", "k4", "k5", "keiyoushi/source/Generated",
            "keiyoushi/source/UrlActivity", "l", "l0", "l1", "l2", "l3", "l4", "l5", "m", "m0",
            "m1", "m2", "m3", "m4", "m5", "n", "n0", "n1", "n2", "n3",
            "n4", "n5", "o", "o0", "o1", "o2", "o3", "o4", "o5", "p",
            "p0", "p1", "p2", "p3", "p4", "p5", "q", "q0", "q1", "q2",
            "q3", "q4", "q5", "r", "r0", "r1", "r2", "r3", "r4", "r5",
            "s", "s0", "s1", "s2", "s3", "s4", "s5", "t", "t0", "t1",
            "t2", "t3", "t4", "t5", "u", "u0", "u1", "u2", "u3", "u4",
            "u5", "v", "v0", "v1", "v2", "v3", "v4", "v5", "w", "w0",
            "w1", "w2", "w3", "w4", "w5", "x", "x0", "x1", "x2", "x3",
            "x4", "x5", "y", "y0", "y1", "y2", "y3", "y4", "y5", "z",
            "z0", "z1", "z2", "z3", "z4", "z5");

    public static void main(String[] args) throws Exception {
        boolean preview = args.length > 0 && args[0].equals("preview");
        if (preview) args = Arrays.copyOfRange(args, 1, args.length);
        boolean mediated = preview && args.length == 3 && "approved-search".equals(args[0])
                && ("default".equals(args[2]) || "completed".equals(args[2]));
        boolean live = mediated || (!preview && Arrays.equals(args, new String[]{"approved-search"}));
        boolean single = args.length == 4 && args[0].equals("operation");
        if (!live && !single && args.length != 0) throw new IllegalArgumentException();
        if (preview && !live && !single) throw new IllegalArgumentException();
        long requested = single || mediated ? Long.parseLong(args[1]) : 2499283573021220255L;
        if (requested != 2499283573021220255L && requested != 4505830566611664829L)
            throw new IllegalArgumentException("Unsupported source");
        String language = requested == 2499283573021220255L ? "en" : "fr";
        var loader = new StockProbe();
        var sourceLoader = new StockProbe();
        sourceLoader.dependencies.put("fixture.FactoryCheck", Files.readAllBytes(Path.of("api/fixture/FactoryCheck.class")));
        StockProbe.isolate(loader, sourceLoader);
        var input = new FileInputStream(FileDescriptor.in);
        var frame = new DataInputStream(input);
        if (frame.readInt() != 118194) throw new SecurityException("Unreviewed APK");
        byte[] apk = new byte[118194];
        frame.readFully(apk);
        if (apk.length != 118194 || !StockProbe.hash(apk).equals("2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04"))
            throw new SecurityException("Unreviewed APK");
        byte[] dex = null;
        try (var zip = new ZipInputStream(new ByteArrayInputStream(apk))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null;) {
                if (Set.of("assets/i18n/messages_en.properties", "assets/i18n/messages_es.properties",
                           "assets/i18n/messages_pt_br.properties", "assets/i18n/messages_ru.properties").contains(entry.getName())) {
                    byte[] file = zip.readNBytes(8193);
                    if (file.length > 8192 || sourceLoader.messages.putIfAbsent(entry.getName(), file) != null)
                        throw new SecurityException();
                }
                if (!entry.getName().equals("classes.dex")) continue;
                if (dex != null) throw new SecurityException();
                dex = zip.readNBytes(164561);
            }
        }
        if (dex == null || !StockProbe.hash(dex).equals("1d6ba044c94a8b398a0e7c33b595c64e85e5177d9ab290550b5ff8afd3480ea9"))
            throw new SecurityException("Unreviewed DEX");
        @SuppressWarnings("unchecked")
        var classes = (Map<String,byte[]>)loader.loadClass("StockConversion")
                .getMethod("factory", byte[].class, Set.class).invoke(null, dex, INVENTORY);
        for (var entry : classes.entrySet())
            if (sourceLoader.dependencies.putIfAbsent(entry.getKey(), entry.getValue()) != null)
                throw new SecurityException();
        if (classes.size() != 186) throw new SecurityException();
        var check = sourceLoader.loadClass("fixture.FactoryCheck");
        check.getMethod("start", InputStream.class, boolean.class, String.class, String.class, String.class)
                .invoke(null, input, live, language, single ? args[2] : "", single ? args[3] : "");
        if (mediated) check.getMethod("bind", long.class, boolean.class)
                .invoke(null, requested, "completed".equals(args[2]));
        if (preview) check.getField("preview").setBoolean(null, true);
        var factory = sourceLoader.loadClass("eu.kanade.tachiyomi.source.SourceFactory");
        var type = Class.forName("keiyoushi.source.Generated", false, sourceLoader);
        if (!factory.isAssignableFrom(type)) throw new SecurityException();
        Object instance = type.getConstructor().newInstance();
        var sources = (List<?>)factory.getMethod("createSources").invoke(instance);
        if (sources.isEmpty() || sources.size() > 128) throw new SecurityException();
        var source = sourceLoader.loadClass("eu.kanade.tachiyomi.source.online.HttpSource");
        var ids = new HashSet<Long>();
        for (Object item : sources) {
            long id = (Long)source.getMethod("getId").invoke(item);
            if (!ids.add(id)) throw new SecurityException();
            if (id == 6404943692147160087L || id == 2499283573021220255L || id == 4505830566611664829L) {
                if (!"MangaDex".equals(source.getMethod("getName").invoke(item))) throw new SecurityException();
                String lang = (String)source.getMethod("getLang").invoke(item);
                if (!(id == 6404943692147160087L ? "all" : id == 2499283573021220255L ? "en" : "fr").equals(lang)) throw new SecurityException();
                if (!Boolean.TRUE.equals(source.getMethod("getSupportsLatest").invoke(item))) throw new SecurityException();
                var filters = (List<?>)source.getMethod("getFilterList").invoke(item);
                if (filters.isEmpty() || filters.size() > 128) throw new SecurityException();
                var types = new TreeMap<String, Integer>();
                for (Object f : filters) {
                    var parent = f.getClass();
                    while (parent != null && !parent.getName().startsWith("eu.kanade.tachiyomi.source.model.Filter$")) parent = parent.getSuperclass();
                    if (parent == null) throw new SecurityException();
                    types.merge(parent.getSimpleName(), 1, Integer::sum);
                }
                if (!types.equals(Map.of("CheckBox", 1, "Group", 9, "Select", 1, "Sort", 1, "Text", 1)))
                    throw new SecurityException();
                if (id == requested)
                    check.getMethod(live ? "approvedSearch" : "offline", Object.class).invoke(null, item);
            }
        }
        if (ids.size() != 62 || !ids.containsAll(List.of(6404943692147160087L, 2499283573021220255L, 4505830566611664829L)))
            throw new SecurityException();
        System.out.print("factory=62");
    }
}
