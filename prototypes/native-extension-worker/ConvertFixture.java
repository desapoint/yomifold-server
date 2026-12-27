import com.googlecode.d2j.dex.Dex2jar;
import com.googlecode.d2j.reader.MultiDexFileReader;
import com.googlecode.dex2jar.tools.BaksmaliBaseDexExceptionHandler;
import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;

public final class ConvertFixture {
    public static byte[] convert(byte[] dex) throws Exception {
        var handler = new BaksmaliBaseDexExceptionHandler();
        var output = new ByteArrayOutputStream();
        Dex2jar.from(MultiDexFileReader.open(dex)).withExceptionHandler(handler)
            .skipDebug(true).computeFrames(true).doTranslate(output);
        if (handler.hasException() || output.size() > 65536) throw new IOException();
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
