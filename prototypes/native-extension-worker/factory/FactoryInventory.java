// Build-time template. Only release-reviewed data may populate these markers.
// No runtime input can register a digest, DEX, entry point or class inventory.
final class FactoryInventory {
    // REVIEW_DIGEST
    static String[] require(String sha) {
        // REVIEW_ROWS
        throw new SecurityException("No reviewed catalogue for this digest");
    }
}
