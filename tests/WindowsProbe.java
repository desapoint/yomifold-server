import java.net.Socket;
import java.net.InetAddress;
import java.nio.file.FileSystemException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;

// Trusted test class only. This directory is never used by the real verifier.
public class WindowsProbe extends ClassLoader {
    private WindowsProbe() { super(null); }

    public static void main(String[] args) throws Exception {
        // Only the test class compiled alongside this launcher, never APK or user input.
        byte[] bytes = Files.readAllBytes(Path.of("WindowsProbe$Fixture.class"));
        var loader = new WindowsProbe();
        InetAddress.getByName("127.0.0.1");
        if (args.length == 3 && args[2].equals("linux-isolated")) {
            var isolate = Class.forName("VerifyPackage").getDeclaredMethod("isolate");
            isolate.setAccessible(true);
            isolate.invoke(null);
        }
        Class<?> fixture = loader.defineClass("WindowsProbe$Fixture", bytes, 0, bytes.length);
        if (fixture.getClassLoader() != loader) throw new AssertionError();
        fixture.getMethod("run", String[].class).invoke(null, (Object)args);
    }

    public static class Fixture {
        private static void requireDenied(FileSystemException ex) throws FileSystemException {
            if (!(ex instanceof java.nio.file.AccessDeniedException) &&
                    !"Operation not permitted".equals(ex.getReason())) throw ex;
        }

        public static void run(String[] args) throws Exception {
            var path = Path.of(args[0]);
            boolean read = true, write = true, connect = true;
            try { Files.readString(path); }
            catch (FileSystemException ex) { requireDenied(ex); read = false; }
            try (var file = Files.newOutputStream(path, StandardOpenOption.WRITE)) { }
            catch (FileSystemException ex) { requireDenied(ex); write = false; }
            try (var socket = new Socket(InetAddress.getByName("127.0.0.1"), Integer.parseInt(args[1]))) { }
            catch (java.io.IOException ex) {
                if (args.length == 3 && !"Operation not permitted".equals(ex.getMessage())) throw ex;
                connect = false;
            }
            catch (ExceptionInInitializerError ex) {
                // Linux can deny the JDK's own socket initialization before connect.
                if (args.length != 3 || !"linux-isolated".equals(args[2]) ||
                        !(ex.getCause() instanceof java.io.IOException io) ||
                        !"Operation not permitted".equals(io.getMessage())) throw ex;
                connect = false;
            }
            System.out.print("read=" + read + ",write=" + write + ",connect=" + connect);
        }
    }
}
