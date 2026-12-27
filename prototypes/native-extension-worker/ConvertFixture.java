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

    public static byte[] convert(byte[] dex) throws Exception {
        var handler = new ConvertFixture();
        var output = new ByteArrayOutputStream();
        Dex2jar.from(MultiDexFileReader.open(dex)).withExceptionHandler(handler)
            .skipDebug(true).computeFrames(true).doTranslate(output);
        if (output.size() > 65536) throw new IOException();
        var data = ByteBuffer.wrap(output.toByteArray());
        int length = data.getInt();
        if (length < 1 || length > 256) throw new IOException();
        byte[] name = new byte[length];
        data.get(name);
        if (!new String(name, StandardCharsets.UTF_8).equals("org/yomifold/synthetic/fixture/SyntheticSource"))
            throw new IOException("Wrong fixture name");
        if (data.getInt() != data.remaining()) throw new IOException();
        byte[] code = new byte[data.remaining()];
        data.get(code);
        return code;
    }
}
