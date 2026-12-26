import com.android.apksig.ApkVerifier;
import com.android.apksig.apk.ApkUtils;
import com.android.apksig.internal.apk.AndroidBinXmlParser;
import com.android.apksig.util.DataSources;
import java.nio.ByteBuffer;
import java.security.MessageDigest;
import java.util.HexFormat;

// A one-shot check of bytes received on stdin. APK content never enters the classpath.
public final class VerifyPackage {
    private static final String ANDROID = "http://schemas.android.com/apk/res/android";

    private static void require(boolean ok) {
        if (!ok) throw new IllegalArgumentException();
    }

    private static String attribute(AndroidBinXmlParser xml, String name, int id) throws Exception {
        String value = null;
        for (int i = 0; i < xml.getAttributeCount(); i++) {
            boolean named = name.equals(xml.getAttributeName(i)) && ANDROID.equals(xml.getAttributeNamespace(i));
            boolean identified = id == xml.getAttributeNameResourceId(i);
            if (!named && !identified) continue;
            require(named && identified && value == null &&
                    xml.getAttributeValueType(i) == AndroidBinXmlParser.VALUE_TYPE_STRING);
            value = xml.getAttributeStringValue(i);
        }
        return value;
    }

    private static void manifest(ByteBuffer data, String[] expected) throws Exception {
        require(data.remaining() <= 1024 * 1024);
        require(expected[1].equals(ApkUtils.getPackageNameFromBinaryAndroidManifest(data.duplicate())));
        require(Long.parseLong(expected[2]) == ApkUtils.getLongVersionCodeFromBinaryAndroidManifest(data.duplicate()));
        var xml = new AndroidBinXmlParser(data);
        boolean root = false, feature = false, app = false, entry = false, inApp = false;
        int event;
        while ((event = xml.next()) != AndroidBinXmlParser.EVENT_END_DOCUMENT) {
            if (event != AndroidBinXmlParser.EVENT_START_ELEMENT) continue;
            require(xml.getNamespace() == null || xml.getNamespace().isEmpty());
            String tag = xml.getName();
            if (xml.getDepth() == 1) {
                require(!root && "manifest".equals(tag));
                require(expected[3].equals(attribute(xml, "versionName", 0x0101021c)));
                root = true;
            } else if (xml.getDepth() == 2) {
                inApp = "application".equals(tag);
                if (inApp) {
                    require(!app);
                    app = true;
                }
                if ("uses-feature".equals(tag) &&
                    "tachiyomi.extension".equals(attribute(xml, "name", 0x01010003))) feature = true;
            } else if (xml.getDepth() == 3 && inApp && "meta-data".equals(tag) &&
                       "tachiyomi.extension.class".equals(attribute(xml, "name", 0x01010003))) {
                String classes = attribute(xml, "value", 0x01010024);
                require(!entry && classes != null && classes.length() <= 4096);
                for (String item : classes.split(";", -1))
                    require(item.matches("\\.?[A-Za-z_$][A-Za-z0-9_$]*(?:\\.[A-Za-z_$][A-Za-z0-9_$]*)*"));
                entry = true;
            }
        }
        require(root && app && feature && entry);
    }

    private static native boolean restrictLinux();

    private static void isolate() throws Exception {
        if (System.getProperty("os.name").startsWith("Windows")) return;
        require("Linux".equals(System.getProperty("os.name")));
        System.load(java.nio.file.Path.of("isolate.so").toAbsolutePath().toString());
        // Warm up trusted providers and open the pinned verifier JAR before locking down.
        Class.forName("com.android.apksig.ApkVerifier");
        java.security.Security.getProviders();
        java.security.Signature.getInstance("SHA256withRSA").getProvider();
        java.security.Signature.getInstance("SHA256withECDSA").getProvider();
        java.security.cert.CertificateFactory.getInstance("X.509");
        MessageDigest.getInstance("SHA-256");
        require(restrictLinux());
    }

    public static void main(String[] args) {
        try {
            isolate();
            require(args.length == 4);
            int maximum = 50 * 1024 * 1024;
            // Buffered System.in asks the pipe for bytes available via ioctl.
            // Read directly so the sandbox can deny every device-control operation.
            var input = new java.io.FileInputStream(java.io.FileDescriptor.in);
            var buffer = new java.io.ByteArrayOutputStream();
            byte[] chunk = new byte[16384];
            for (int read; (read = input.read(chunk)) != -1;) {
                require(read > 0 && read <= maximum - buffer.size());
                buffer.write(chunk, 0, read);
            }
            byte[] bytes = buffer.toByteArray();
            require(bytes.length > 0 && bytes.length <= maximum);
            var source = DataSources.asDataSource(ByteBuffer.wrap(bytes));
            var result = new ApkVerifier.Builder(source).build().verify();
            require(result.isVerified() && (result.isVerifiedUsingV2Scheme() || result.isVerifiedUsingV3Scheme()));
            require(result.getSignerCertificates().size() == 1);
            var sha = MessageDigest.getInstance("SHA-256");
            var signer = sha.digest(result.getSignerCertificates().get(0).getEncoded());
            require(HexFormat.of().formatHex(signer).equals(args[0]));
            manifest(ApkUtils.getAndroidManifest(source), args);
            System.out.print(HexFormat.of().formatHex(sha.digest(bytes)));
        } catch (Exception failure) {
            System.exit(1);
        }
    }
}
