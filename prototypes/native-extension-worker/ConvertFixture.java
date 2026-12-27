import com.googlecode.d2j.dex.Dex2jar;
import com.googlecode.d2j.reader.MultiDexFileReader;
import com.googlecode.d2j.dex.DexExceptionHandler;
import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;

public final class ConvertFixture implements DexExceptionHandler {
    @Override public void handleFileException(Exception e) {
        throw new IllegalArgumentException("Fixture conversion failed", e);
    }

    @Override public void handleMethodTranslateException(com.googlecode.d2j.Method method,
            com.googlecode.d2j.node.DexMethodNode node, org.objectweb.asm.MethodVisitor visitor, Exception e) {
        throw new IllegalArgumentException("Fixture method conversion failed", e);
    }

    public static java.util.Map<String,byte[]> convert(byte[] dex, boolean source) throws Exception {
        var handler = new ConvertFixture();
        var output = new ByteArrayOutputStream();
        Dex2jar.from(MultiDexFileReader.open(dex)).withExceptionHandler(handler)
            .skipDebug(true).computeFrames(true).doTranslate(output);
        if (output.size() > 65536) throw new IOException();
        var data = ByteBuffer.wrap(output.toByteArray());
        String main = "org/yomifold/synthetic/fixture/SyntheticSource";
        var expected = source ? java.util.Set.of(main, "org/yomifold/synthetic/fixture/ReferenceCatalogue")
                : java.util.Set.of(main);
        var classes = new java.util.HashMap<String,byte[]>();
        while (data.hasRemaining()) {
            int length = data.getInt();
            if (length < 1 || length > 256 || length > data.remaining()) throw new IOException();
            byte[] name = new byte[length];
            data.get(name);
            String path = new String(name, StandardCharsets.UTF_8);
            if (!expected.contains(path)) throw new IOException("Unexpected fixture class");
            int size = data.getInt();
            if (size <= 0 || size > data.remaining()) throw new IOException();
            byte[] code = new byte[size];
            data.get(code);
            if (classes.put(path.replace('/', '.'), code) != null) throw new IOException("Repeated class");
        }
        if (classes.size() != expected.size()) throw new IOException("Missing fixture class");
        return classes;
    }
}
