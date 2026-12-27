package android.util;

public final class Base64 {
    public static String encodeToString(byte[] value, int flags) {
        if (value.length > 8192 || flags != 2) throw new IllegalArgumentException();
        return java.util.Base64.getEncoder().encodeToString(value);
    }
    public static byte[] decode(String value, int flags) {
        if (value.length() > 12288 || flags != 0 && flags != 2) throw new IllegalArgumentException();
        return java.util.Base64.getDecoder().decode(value);
    }
}
