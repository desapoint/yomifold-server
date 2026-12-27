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
        byte[] buffer = new byte[65537];
        byte[] apk = Arrays.copyOf(buffer, input.readNBytes(buffer, 0, buffer.length));
        if (apk.length > 65536 || !HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(apk))
                .equals(FixturePin.APK)) throw new SecurityException("Unexpected fixture");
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
                .equals("7c81b474b97a7616f024d4d613b38408cb4a5c1b7b41ef2bb4f60a44d9a0f5d3"))
            throw new SecurityException("Not the reviewed single-class fixture");
        byte[] code = (byte[])loader.loadClass("ConvertFixture").getMethod("convert", byte[].class).invoke(null, dex);
        String name = "org.yomifold.synthetic.fixture.SyntheticSource";
        var fixture = new DexProbe().defineClass(name, code, 0, code.length);
        Object instance = fixture.getConstructor().newInstance();
        if (!"signed storage testing only".equals(fixture.getField("PURPOSE").get(instance)))
            throw new SecurityException();
        System.out.print("synthetic-instance");
    }
}
