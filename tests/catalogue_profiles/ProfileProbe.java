import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.zip.*;

// Compiled only into a disposable offline stage. Pins are generated at fixture build time.
public final class ProfileProbe {
    public static void main(String[] args) throws Exception {
        if (args.length != 0) throw new SecurityException();
        var loader = new StockProbe();
        var api = new StockProbe();
        api.dependencies.put("fixture.CatalogueProfile", Files.readAllBytes(Path.of("api/fixture/CatalogueProfile.class")));
        Class.forName("ProfilePins");
        StockProbe.isolate(loader, api);
        var in = new DataInputStream(new FileInputStream(FileDescriptor.in));
        int size = in.readInt();
        if (size < 1 || size > 65536) throw new SecurityException();
        byte[] apk = in.readNBytes(size);
        if (apk.length != size) throw new SecurityException();
        String[] profile = ProfilePins.require(StockProbe.hash(apk));
        byte[] dex = null;
        try (var zip = new ZipInputStream(new ByteArrayInputStream(apk))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null;) {
                if (!entry.getName().endsWith(".dex")) continue;
                if (dex != null || !"classes.dex".equals(entry.getName())) throw new SecurityException();
                dex = zip.readNBytes(65537);
            }
        }
        if (dex == null || !StockProbe.hash(dex).equals(profile[0])) throw new SecurityException();
        Set<String> inventory = Set.of(Arrays.copyOfRange(profile, 2, profile.length));
        @SuppressWarnings("unchecked")
        var classes = (Map<String,byte[]>)loader.loadClass("StockConversion")
            .getMethod("profile", byte[].class, String.class, Set.class).invoke(null, dex, profile[0], inventory);
        for (var item : classes.entrySet())
            if (api.dependencies.putIfAbsent(item.getKey(), item.getValue()) != null) throw new SecurityException();
        if (!classes.containsKey(profile[1])) throw new SecurityException();
        Object instance = Class.forName(profile[1], false, api).getConstructor().newInstance();
        System.out.print(api.loadClass("fixture.CatalogueProfile").getMethod("run", Object.class, DataInputStream.class)
            .invoke(null, instance, in));
    }
}
