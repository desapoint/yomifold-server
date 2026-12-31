// Release inventory is deliberately empty until a package and its transport are reviewed.
// No runtime input can register a digest, DEX, entry point or class inventory.
final class FactoryInventory {
    static String[] require(String sha) {
        throw new SecurityException("No reviewed catalogue for this digest");
    }
}
