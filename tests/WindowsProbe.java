import java.net.Socket;
import java.net.InetAddress;
import java.nio.file.AccessDeniedException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;

// Trusted test class only. This directory is never used by the real verifier.
public class WindowsProbe {
    public static void main(String[] args) throws Exception {
        var path = Path.of(args[0]);
        boolean read = true, write = true, connect = true;
        try { Files.readString(path); }
        catch (AccessDeniedException ex) { read = false; }
        try (var file = Files.newOutputStream(path, StandardOpenOption.WRITE)) { }
        catch (AccessDeniedException ex) { write = false; }
        try (var socket = new Socket(InetAddress.getByName("127.0.0.1"), Integer.parseInt(args[1]))) { }
        catch (java.io.IOException ex) { connect = false; }
        System.out.print("read=" + read + ",write=" + write + ",connect=" + connect);
    }
}
