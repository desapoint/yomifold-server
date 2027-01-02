import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.zip.*;

// Only compiled-in reviews may select DEX, entry point and class inventory.
public final class FactoryCatalogue {
    public static void main(String[] args) throws Exception {
        if (args.length != 0) throw new SecurityException();
        Class.forName("FactoryInventory");
        var loader = new StockProbe();
        var api = new StockProbe();
        api.dependencies.put("fixture.CatalogueProfile", Files.readAllBytes(Path.of("api/fixture/CatalogueProfile.class")));
        StockProbe.isolate(loader, api);
        var in = new DataInputStream(new FileInputStream(FileDescriptor.in));
        int size = in.readInt();
        if (size < 1 || size > 512 * 1024) throw new SecurityException();
        byte[] apk = in.readNBytes(size);
        if (apk.length != size) throw new SecurityException();
        String[] profile = FactoryInventory.require(StockProbe.hash(apk));
        // A compiled inventory key reuses the previously qualified conversion envelope.
        boolean indexed = profile.length == 3 && profile[2].equals("@inventory89");
        int maxDex = indexed ? 96 * 1024 : 65536;
        byte[] dex = null;
        try (var zip = new ZipInputStream(new ByteArrayInputStream(apk))) {
            byte[] scratch = new byte[8192];
            int remaining = 1024 * 1024, entries = 0;
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null;) {
                if (++entries > 256) throw new SecurityException();
                if (!entry.getName().endsWith(".dex")) {
                    for (int n; (n = zip.read(scratch)) != -1;)
                        if ((remaining -= n) < 0) throw new SecurityException();
                    continue;
                }
                if (dex != null || !"classes.dex".equals(entry.getName())) throw new SecurityException();
                dex = zip.readNBytes(maxDex + 1);
                if (dex.length > maxDex || (remaining -= dex.length) < 0) throw new SecurityException();
            }
        }
        if (dex == null || !StockProbe.hash(dex).equals(profile[0])) throw new SecurityException();
        if (indexed && !Set.of(
                "75619cce1961265bbe35e8a00cebc57c2ee336105599f66140959d9f5d22d5cb",
                "f0f2918aedf12c6151744530d7d3578a3544978e41706bf5662b21ea3bdab7d2").contains(profile[0]))
            throw new SecurityException();
        Set<String> inventory = Set.of(Arrays.copyOfRange(profile, 2, profile.length));
        var conversion = loader.loadClass("StockConversion");
        @SuppressWarnings("unchecked")
        var classes = (Map<String,byte[]>)(indexed
            ? conversion.getMethod("convert", byte[].class).invoke(null, dex)
            : conversion.getMethod("profile", byte[].class, String.class, Set.class).invoke(null, dex, profile[0], inventory));
        for (var item : classes.entrySet())
            if (api.dependencies.putIfAbsent(item.getKey(), item.getValue()) != null) throw new SecurityException();
        if (!classes.containsKey(profile[1])) throw new SecurityException();
        Object instance = Class.forName(profile[1], false, api).getConstructor().newInstance();
        System.out.print(api.loadClass("fixture.CatalogueProfile").getMethod("run", Object.class, DataInputStream.class)
            .invoke(null, instance, in));
    }
}
