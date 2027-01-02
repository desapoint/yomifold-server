// Exact signed profile only. No general APK entry point or filesystem output.
import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;

public final class StockProbe extends ClassLoader {
    final Map<String, byte[]> dependencies = new HashMap<>();

    final Map<String, byte[]> messages = new HashMap<>();
    @Override public InputStream getResourceAsStream(String name) {
        var bytes = messages.get(name);
        return bytes == null ? null : new ByteArrayInputStream(bytes);
    }

    StockProbe() { super(ClassLoader.getPlatformClassLoader()); }

    @Override protected Class<?> findClass(String name) throws ClassNotFoundException {
        byte[] bytes = dependencies.get(name);
        if (bytes == null) throw new ClassNotFoundException(name);
        return defineClass(name, bytes, 0, bytes.length);
    }

    static void isolate(StockProbe loader, StockProbe sourceLoader) throws Exception {
        {
            // OkHttp asks the JDK for GMT. Load the bundled timezone table before open is denied.
            TimeZone.getTimeZone("GMT");
            for (String path : List.of("eu/kanade/tachiyomi/source/ConfigurableSource", "eu/kanade/tachiyomi/source/Source", "eu/kanade/tachiyomi/source/SourceFactory",
                    "eu/kanade/tachiyomi/source/CatalogueSource",
                    "androidx/preference/Preference$OnPreferenceChangeListener", "androidx/preference/Preference","androidx/preference/EditTextPreference",
                    "androidx/preference/EditTextPreference$OnBindEditTextListener", "android/widget/EditText",
                    "androidx/preference/ListPreference","androidx/preference/MultiSelectListPreference", "androidx/preference/SwitchPreferenceCompat",
                    "androidx/preference/PreferenceScreen", "fixture/WorkerDispatcher", "fixture/StockCheck", "fixture/CatalogueCall", "android/os/SystemClock", "android/os/Build$VERSION", "eu/kanade/tachiyomi/AppInfo", "android/os/LocaleList", "android/util/Base64", "android/app/Application", "fixture/SourceCheck$AppRef", "fixture/FixtureFeed$Reply",
                    "fixture/FixtureFeed$CancelCheck",
                    "uy/kohesive/injekt/InjektKt", "uy/kohesive/injekt/api/InjektScope",
                    "uy/kohesive/injekt/api/InjektFactory", "uy/kohesive/injekt/api/FullTypeReference",
                    "android/content/SharedPreferences", "android/content/SharedPreferences$Editor",
                    "android/content/Context", "android/content/Context$Store", "android/content/Context$Changes",
                    "eu/kanade/tachiyomi/network/NetworkHelper$UncaughtExceptionInterceptor",
                    "eu/kanade/tachiyomi/network/NetworkHelper$UserAgentInterceptor",
                    "eu/kanade/tachiyomi/network/NetworkHelper$CloudflareInterceptor",
                    "eu/kanade/tachiyomi/network/HttpException", "eu/kanade/tachiyomi/network/NetworkHelper", "okhttp3/OkHttpClient", "okhttp3/OkHttpClient$Slot",
                    "okhttp3/OkHttpClient$Builder", "okhttp3/OkHttpClient$Step",
                    "eu/kanade/tachiyomi/source/model/Filter", "eu/kanade/tachiyomi/source/model/Filter$CheckBox",
                    "eu/kanade/tachiyomi/source/model/Filter$Sort", "eu/kanade/tachiyomi/source/model/Filter$Sort$Selection", "eu/kanade/tachiyomi/source/model/Filter$Text", "eu/kanade/tachiyomi/source/model/Filter$Group", "eu/kanade/tachiyomi/source/model/Filter$Select", "eu/kanade/tachiyomi/source/model/Filter$TriState",
                    "eu/kanade/tachiyomi/source/model/Filter$Header", "eu/kanade/tachiyomi/source/model/FilterList", "eu/kanade/tachiyomi/source/model/MangasPage",
                    "eu/kanade/tachiyomi/source/model/SManga$Companion", "eu/kanade/tachiyomi/source/model/SManga$Entry",
                    "eu/kanade/tachiyomi/source/model/SManga$ContentRating",
                    "eu/kanade/tachiyomi/source/model/SManga$ReadingMode",
                    "eu/kanade/tachiyomi/source/model/SManga$Tracker",
                    "eu/kanade/tachiyomi/source/model/SManga$Stats",
                    "eu/kanade/tachiyomi/source/model/SManga$Rating",
                    "eu/kanade/tachiyomi/source/model/SManga$ExternalLink",
                    "eu/kanade/tachiyomi/source/model/SManga$ExtraInfo",
                    "eu/kanade/tachiyomi/source/model/UpdateStrategy",
                    "android/net/Uri", "eu/kanade/tachiyomi/source/model/SChapter$Companion", "eu/kanade/tachiyomi/source/model/SChapter$Value", "eu/kanade/tachiyomi/source/model/SChapter$Stats", "eu/kanade/tachiyomi/source/model/SChapter$Thumbnail", "eu/kanade/tachiyomi/source/model/Page", "eu/kanade/tachiyomi/source/model/SMangaUpdate", "eu/kanade/tachiyomi/source/model/SChapter$ContentAccess",
                    "eu/kanade/tachiyomi/source/model/SChapter$ContentAccess$Open",
                    "eu/kanade/tachiyomi/source/model/SChapter$ContentAccess$Locked",
                    "eu/kanade/tachiyomi/source/model/SChapter$ContentAccess$Unlocked",
                    "eu/kanade/tachiyomi/source/model/SChapter$ContentAccess$Scheduled",
                    "eu/kanade/tachiyomi/source/model/SChapter", "eu/kanade/tachiyomi/source/model/SManga", "fixture/FixtureFeed",
                    "fixture/FixtureFeed$Response", "eu/kanade/tachiyomi/source/online/HttpSource", "fixture/SourceCheck")) {
                sourceLoader.dependencies.put(path.replace('/', '.'), Files.readAllBytes(Path.of("api", path + ".class")));
            }
            for (String jar : List.of("kotlinx-serialization-json-okio-jvm-1.11.0.jar", "jsoup-1.22.2.jar", "kotlinx-coroutines-core-jvm-1.11.0.jar", "kotlin.jar", "kotlinx-serialization-core-jvm-1.11.0.jar",
                    "kotlinx-serialization-json-jvm-1.11.0.jar", "kotlinx-serialization-protobuf-jvm-1.11.0.jar",
                    "okhttp-jvm-5.4.0.jar", "okio-jvm-3.17.0.jar", "okhttp-brotli-5.4.0.jar", "okhttp-zstd-5.4.0.jar")) {
                try (var dependency = new ZipFile(jar)) {
                    for (var entry : Collections.list(dependency.entries())) {
                        String path = entry.getName();
                        if (path.equals("okhttp3/OkHttpClient.class") || path.startsWith("okhttp3/OkHttpClient$")) continue;
                        if (!(path.startsWith("org/jsoup/") || path.startsWith("kotlinx/coroutines/") || path.startsWith("kotlin/") || path.startsWith("kotlinx/serialization/")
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
        try (var zip = new ZipFile("converter.jar")) {
            for (var file : Collections.list(zip.entries())) {
                String path = file.getName();
                if (!path.endsWith(".class") || !(path.startsWith("com/googlecode/d2j/") ||
                        path.startsWith("com/googlecode/dex2jar/") || path.startsWith("org/objectweb/asm/"))) continue;
                try (var input = zip.getInputStream(file)) {
                    loader.dependencies.put(path.substring(0, path.length()-6).replace('/', '.'), input.readAllBytes());
                }
            }
        }
        loader.dependencies.put("StockConversion", Files.readAllBytes(Path.of("StockConversion.class")));
        loader.dependencies.put("StockConversion$Constructors", Files.readAllBytes(Path.of("StockConversion$Constructors.class")));
        // Resolve the pinned legacy ASM type while the JVM can still load libverify.
        loader.loadClass("org.objectweb.asm.Type").getDeclaredMethods();
        var isolate = Class.forName("VerifyPackage").getDeclaredMethod("isolate");
        isolate.setAccessible(true);
        isolate.invoke(null);
    }


    public static void main(String[] args) throws Exception {
        var loader = new StockProbe();
        var sourceLoader = new StockProbe();
        boolean browse = args.length == 1 && args[0].equals("browse");
        boolean reading = args.length == 1 && args[0].equals("read");
        if (!reading && !browse && args.length != 0) throw new IllegalArgumentException();
        isolate(loader, sourceLoader);
        var input = new FileInputStream(FileDescriptor.in);
        var frame = new DataInputStream(input);
        int length = frame.readInt();
        boolean rebuild = length == 109971;
        if (!rebuild && length != 109903) throw new SecurityException("Unreviewed APK");
        byte[] apk = new byte[length];
        frame.readFully(apk);
        if (!hash(apk).equals(rebuild
                ? "477762ecb7579319e6fb93725d36818b54e391779ddb677364fb90fbd48cd46b"
                : "9b4db1d74811a61dc3a1e6051eec9123205793d99dbf1e6971edb5152c1006b7"))
            throw new SecurityException("Unreviewed APK");
        byte[] dex = null;
        try (var zip = new ZipInputStream(new ByteArrayInputStream(apk))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null;) {
                if (!entry.getName().equals("classes.dex")) continue;
                if (dex != null) throw new SecurityException();
                dex = zip.readNBytes(rebuild ? 94665 : 94373);
            }
        }
        if (dex == null || !hash(dex).equals(rebuild
                ? "f0f2918aedf12c6151744530d7d3578a3544978e41706bf5662b21ea3bdab7d2"
                : "75619cce1961265bbe35e8a00cebc57c2ee336105599f66140959d9f5d22d5cb"))
            throw new SecurityException("Unreviewed DEX");
        @SuppressWarnings("unchecked")
        var classes = (Map<String,byte[]>)loader.loadClass("StockConversion")
                .getMethod("profile", byte[].class, String.class, int.class, String.class)
                .invoke(null, dex, hash(dex), 89, "783a0a0c920acf536c39f4489fdc45ec797f4ad69676e9a6cd6c6e53f517e0d5");
        for (var entry : classes.entrySet())
            if (sourceLoader.dependencies.putIfAbsent(entry.getKey(), entry.getValue()) != null)
                throw new SecurityException();
        var type = Class.forName("keiyoushi.source.Generated", false, sourceLoader);
        var instance = type.getConstructor().newInstance();
        Class<?> api = sourceLoader.loadClass("eu.kanade.tachiyomi.source.online.HttpSource");
        if (!api.isInstance(instance)) throw new SecurityException();
        if (!"Pepper&Carrot".equals(api.getMethod("getName").invoke(instance)) ||
                !Long.valueOf(279282683217001983L).equals(api.getMethod("getId").invoke(instance)))
            throw new SecurityException("Wrong source identity");
        String result = (String)sourceLoader.loadClass("fixture.StockCheck").getMethod("check", Object.class, InputStream.class, boolean.class, boolean.class)
                .invoke(null, instance, input, browse || reading, reading);
        System.out.print(result);
    }

    static String hash(byte[] data) throws Exception {
        return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(data));
    }
}
