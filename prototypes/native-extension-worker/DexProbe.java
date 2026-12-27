// Development test only. No general APK entry point or filesystem output.
import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;

public final class DexProbe extends ClassLoader {
    private final Map<String, byte[]> dependencies = new HashMap<>();

    private DexProbe() { super(ClassLoader.getPlatformClassLoader()); }

    @Override protected Class<?> findClass(String name) throws ClassNotFoundException {
        byte[] bytes = dependencies.get(name);
        if (bytes == null) throw new ClassNotFoundException(name);
        return defineClass(name, bytes, 0, bytes.length);
    }

    public static void main(String[] args) throws Exception {
        var loader = new DexProbe();
        var sourceLoader = new DexProbe();
        boolean source = args.length == 2 && args[1].equals("source");
        if (source) {
            // OkHttp asks the JDK for GMT. Load the bundled timezone table before open is denied.
            TimeZone.getTimeZone("GMT");
            for (String path : List.of("eu/kanade/tachiyomi/source/Source", "eu/kanade/tachiyomi/source/SourceFactory",
                    "eu/kanade/tachiyomi/source/CatalogueSource",
                    "android/app/Application", "fixture/SourceCheck$AppRef", "fixture/FixtureFeed$Reply",
                    "fixture/FixtureFeed$CancelCheck",
                    "uy/kohesive/injekt/InjektKt", "uy/kohesive/injekt/api/InjektScope",
                    "uy/kohesive/injekt/api/InjektFactory", "uy/kohesive/injekt/api/FullTypeReference",
                    "android/content/SharedPreferences", "android/content/SharedPreferences$Editor",
                    "android/content/Context", "android/content/Context$Store", "android/content/Context$Changes",
                    "eu/kanade/tachiyomi/network/NetworkHelper$UncaughtExceptionInterceptor",
                    "eu/kanade/tachiyomi/network/NetworkHelper$UserAgentInterceptor",
                    "eu/kanade/tachiyomi/network/NetworkHelper$CloudflareInterceptor",
                    "eu/kanade/tachiyomi/network/NetworkHelper", "okhttp3/OkHttpClient", "okhttp3/OkHttpClient$Slot",
                    "okhttp3/OkHttpClient$Builder", "okhttp3/OkHttpClient$Step",
                    "eu/kanade/tachiyomi/source/model/FilterList", "eu/kanade/tachiyomi/source/model/MangasPage",
                    "eu/kanade/tachiyomi/source/model/SManga$Companion", "eu/kanade/tachiyomi/source/model/SManga$Entry",
                    "eu/kanade/tachiyomi/source/model/SManga$ContentRating",
                    "eu/kanade/tachiyomi/source/model/SManga$ReadingMode",
                    "eu/kanade/tachiyomi/source/model/SManga$Tracker",
                    "eu/kanade/tachiyomi/source/model/SManga$Stats",
                    "eu/kanade/tachiyomi/source/model/SManga$Rating",
                    "eu/kanade/tachiyomi/source/model/SManga$ExternalLink",
                    "eu/kanade/tachiyomi/source/model/SManga$ExtraInfo",
                    "eu/kanade/tachiyomi/source/model/UpdateStrategy",
                    "eu/kanade/tachiyomi/source/model/SManga", "fixture/FixtureFeed",
                    "fixture/FixtureFeed$Response", "eu/kanade/tachiyomi/source/online/HttpSource", "fixture/SourceCheck")) {
                sourceLoader.dependencies.put(path.replace('/', '.'), Files.readAllBytes(Path.of("api", path + ".class")));
            }
            for (String jar : List.of("kotlin.jar", "kotlinx-serialization-core-jvm-1.11.0.jar",
                    "kotlinx-serialization-json-jvm-1.11.0.jar", "kotlinx-serialization-protobuf-jvm-1.11.0.jar",
                    "okhttp-4.12.0.jar", "okio-jvm-3.6.0.jar")) {
                try (var dependency = new ZipFile(jar)) {
                    for (var entry : Collections.list(dependency.entries())) {
                        String path = entry.getName();
                        if (path.equals("okhttp3/OkHttpClient.class") || path.startsWith("okhttp3/OkHttpClient$")) continue;
                        if (!(path.startsWith("kotlin/") || path.startsWith("kotlinx/serialization/")
                                || path.startsWith("okhttp3/") || path.startsWith("okio/"))
                                || !path.endsWith(".class")) continue;
                        try (var input = dependency.getInputStream(entry)) {
                            sourceLoader.dependencies.put(path.substring(0, path.length()-6).replace('/', '.'), input.readAllBytes());
                        }
                    }
                }
            }
        }
        // Only trusted, pinned build inputs are opened before lockdown.
        try (var zip = new ZipFile(args[0])) {
            for (var file : Collections.list(zip.entries())) {
                String path = file.getName();
                if (!path.endsWith(".class") || !(path.startsWith("com/googlecode/d2j/") ||
                        path.startsWith("com/googlecode/dex2jar/") || path.startsWith("org/objectweb/asm/"))) continue;
                try (var input = zip.getInputStream(file)) {
                    loader.dependencies.put(path.substring(0, path.length()-6).replace('/', '.'), input.readAllBytes());
                }
            }
        }
        loader.dependencies.put("ConvertFixture", Files.readAllBytes(Path.of("ConvertFixture.class")));
        // Resolve the pinned legacy ASM type while the JVM can still load libverify.
        loader.loadClass("org.objectweb.asm.Type").getDeclaredMethods();
        var isolate = Class.forName("VerifyPackage").getDeclaredMethod("isolate");
        isolate.setAccessible(true);
        isolate.invoke(null);
        var input = new FileInputStream(FileDescriptor.in);
        long sourceId = 0;
        int mode = 0, page = 0;
        String query = "";
        if (source) {
            var frame = new DataInputStream(input);
            sourceId = frame.readLong();
            mode = frame.readUnsignedByte();
            page = frame.readUnsignedShort();
            int length = frame.readUnsignedByte();
            if (sourceId == 0 || page < 1 || page > 10000 || length > 64 ||
                    mode < 1 || mode > 3 || (mode == 3) != (length > 0)) throw new SecurityException();
            byte[] text = new byte[length];
            frame.readFully(text);
            query = new String(text, java.nio.charset.StandardCharsets.UTF_8);
        }
        int size = source ? new DataInputStream(input).readInt() : 65537;
        if (source && (size < 1 || size > 65536)) throw new SecurityException();
        byte[] buffer = new byte[size];
        byte[] apk = Arrays.copyOf(buffer, input.readNBytes(buffer, 0, buffer.length));
        if (apk.length > 65536 || !HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(apk))
                .equals(source ? FixturePin.SOURCE : FixturePin.APK)) throw new SecurityException("Unexpected fixture");
        byte[] dex = null;
        try (var zip = new ZipInputStream(new ByteArrayInputStream(apk))) {
            for (ZipEntry e; (e = zip.getNextEntry()) != null;) {
                if (!e.getName().equals("classes.dex")) continue;
                if (dex != null) throw new SecurityException();
                dex = zip.readNBytes(16385);
                if (dex.length > 16384) throw new SecurityException();
            }
        }
        if (dex == null || !HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(dex))
                .equals(source ? "932d472ef74663b359fcc52e86a20d9e14c2605b20c9e2ff9254b2bbb02c2c8c"
                        : "7c81b474b97a7616f024d4d613b38408cb4a5c1b7b41ef2bb4f60a44d9a0f5d3"))
            throw new SecurityException("Not a reviewed fixture");
        @SuppressWarnings("unchecked")
        var classes = (Map<String,byte[]>)loader.loadClass("ConvertFixture")
                .getMethod("convert", byte[].class, boolean.class).invoke(null, dex, source);
        for (var entry : classes.entrySet())
            if (sourceLoader.dependencies.putIfAbsent(entry.getKey(), entry.getValue()) != null)
                throw new SecurityException("Fixture shadows host dependency");
        String name = "org.yomifold.synthetic.fixture.SyntheticSource";
        var fixture = sourceLoader.loadClass(name);
        Object instance = fixture.getConstructor().newInstance();
        if (source) {
            Object result = sourceLoader.loadClass("fixture.SourceCheck").getMethod("check", Object.class, InputStream.class,
                    long.class, int.class, int.class, String.class).invoke(null, instance, input, sourceId, mode, page, query);
            System.out.print(result);
            return;
        }
        if (!"signed storage testing only".equals(fixture.getField("PURPOSE").get(instance)))
            throw new SecurityException();
        System.out.print("synthetic-instance");
    }
}
