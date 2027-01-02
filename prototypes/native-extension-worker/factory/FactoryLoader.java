// Exact signed profile only. No general APK entry point or filesystem output.
import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;

abstract class FactoryLoader {
    abstract void prepare(Class<?> check, DataInputStream frame, String language, long requested) throws Exception;

    final void run(long requested, String handler, String operation) throws Exception {
        if (requested != 2499283573021220255L && requested != 4505830566611664829L)
            throw new IllegalArgumentException("Unsupported source");
        String language = requested == 2499283573021220255L ? "en" : "fr";
        var loader = new StockProbe();
        var sourceLoader = new StockProbe();
        sourceLoader.dependencies.put("fixture." + handler, Files.readAllBytes(Path.of("api/fixture", handler + ".class")));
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
                .getMethod("profile", byte[].class, String.class, int.class, String.class)
                .invoke(null, dex, "1d6ba044c94a8b398a0e7c33b595c64e85e5177d9ab290550b5ff8afd3480ea9", 186,
                    "1f62ea5ebe6094d625a2c95bf081dea04d43dcb76daa82089af3867f9ffcd362");
        for (var entry : classes.entrySet())
            if (sourceLoader.dependencies.putIfAbsent(entry.getKey(), entry.getValue()) != null)
                throw new SecurityException();
        if (classes.size() != 186) throw new SecurityException();
        var check = sourceLoader.loadClass("fixture." + handler);
        prepare(check, frame, language, requested);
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
                    check.getMethod(operation, Object.class).invoke(null, item);
            }
        }
        if (ids.size() != 62 || !ids.containsAll(List.of(6404943692147160087L, 2499283573021220255L, 4505830566611664829L)))
            throw new SecurityException();
        System.out.print("factory=62");
    }
}
