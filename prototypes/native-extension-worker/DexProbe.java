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
            for (String path : List.of("eu/kanade/tachiyomi/source/Source", "eu/kanade/tachiyomi/source/SourceFactory",
                    "eu/kanade/tachiyomi/source/model/FilterList", "eu/kanade/tachiyomi/source/model/MangasPage",
                    "eu/kanade/tachiyomi/source/model/SManga", "fixture/FixtureFeed", "fixture/SourceCheck")) {
                sourceLoader.dependencies.put(path.replace('/', '.'), Files.readAllBytes(Path.of("api", path + ".class")));
            }
            try (var kotlin = new ZipFile("kotlin.jar")) {
                for (String type : List.of("Continuation", "CoroutineContext", "EmptyCoroutineContext")) {
                    String path = "kotlin/coroutines/" + type;
                    try (var input = kotlin.getInputStream(kotlin.getEntry(path + ".class"))) {
                        sourceLoader.dependencies.put(path.replace('/', '.'), input.readAllBytes());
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
        byte[] reply = new byte[32];
        if (source && input.readNBytes(reply, 0, reply.length) != reply.length) throw new EOFException();
        byte[] buffer = new byte[65537];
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
                .equals(source ? "361dfe77d180d027592b8002dc0bf41ca6e4aedd2330623b8826a12707e7c9d0"
                        : "7c81b474b97a7616f024d4d613b38408cb4a5c1b7b41ef2bb4f60a44d9a0f5d3"))
            throw new SecurityException("Not the reviewed single-class fixture");
        byte[] code = (byte[])loader.loadClass("ConvertFixture").getMethod("convert", byte[].class).invoke(null, dex);
        String name = "org.yomifold.synthetic.fixture.SyntheticSource";
        var fixture = sourceLoader.defineClass(name, code, 0, code.length);
        Object instance = fixture.getConstructor().newInstance();
        if (source) {
            String title = new String(reply, java.nio.charset.StandardCharsets.US_ASCII);
            if (!title.matches("[0-9a-f]{32}")) throw new SecurityException();
            Object result = sourceLoader.loadClass("fixture.SourceCheck").getMethod("check", Object.class, String.class,
                    long.class, int.class, int.class, String.class).invoke(null, instance, title, sourceId, mode, page, query);
            System.out.print(result);
            return;
        }
        if (!"signed storage testing only".equals(fixture.getField("PURPOSE").get(instance)))
            throw new SecurityException();
        System.out.print("synthetic-instance");
    }
}
