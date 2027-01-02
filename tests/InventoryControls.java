import java.util.List;
import java.util.Set;

// Metadata only. No APK loading or conversion outside the sandbox.
public final class InventoryControls {
    private static final String PIN = "c935981d29be197f708ca7dd4d696f1e3d391910a38022a596e4baf538d27b49";

    private static void deny(List<String> names, int count, String pin) throws Exception {
        try { StockConversion.verifyInventory(names, count, pin); }
        catch (SecurityException expected) { return; }
        throw new AssertionError("Unreviewed inventory accepted");
    }

    public static void main(String[] args) throws Exception {
        var valid = List.of("Lexample/Shelf;", "Lexample/Factory;");
        if (!StockConversion.verifyInventory(valid, 2, PIN).equals(Set.of("example/Factory", "example/Shelf")))
            throw new AssertionError("Canonical ordering changed");
        deny(valid, 1, PIN);
        deny(valid, 2, "0".repeat(64));
        deny(List.of("Lexample/Shelf;", "Lexample/Shelf;"), 2, PIN);
        deny(List.of("Lexample/Other;", "Lexample/Factory;"), 2, PIN);
        deny(List.of("Lexample/Factory\nexample/Shelf;"), 1, PIN);
        deny(List.of("Lexample.Factory;", "Lexample/Shelf;"), 2, PIN);
        System.out.println("Inventory digest, count, alias and substitution controls passed.");
    }
}
