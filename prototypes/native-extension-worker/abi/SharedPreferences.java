package android.content;

// Original subset of Android's public API. No system or persistent backing store.
public interface SharedPreferences {
    String getString(String key, String fallback);
    long getLong(String key, long fallback);
    boolean getBoolean(String key, boolean fallback);
    boolean contains(String key);
    java.util.Set<String> getStringSet(String key, java.util.Set<String> fallback);
    Editor edit();
    interface Editor {
        Editor putString(String key, String value);
        Editor putLong(String key, long value);
        Editor putBoolean(String key, boolean value);
        Editor remove(String key);
        void apply();
    }
}
