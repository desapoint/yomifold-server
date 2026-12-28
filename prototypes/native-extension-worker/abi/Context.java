package android.content;

import java.util.HashMap;
import java.util.Map;

// One context per invocation. Names are opaque map keys, never paths.
public class Context {
    private final Map<String, Store> stores = new HashMap<>();

    private static void check(String name) {
        if (name == null || name.isEmpty() || name.length() > 128) throw new IllegalArgumentException();
    }

    public synchronized SharedPreferences getSharedPreferences(String name, int mode) {
        check(name);
        if (mode != 0) throw new SecurityException();
        Store found = stores.get(name);
        if (found == null) {
            if (stores.size() >= 8) throw new IllegalStateException();
            stores.put(name, found = new Store());
        }
        return found;
    }

    private static final class Store implements SharedPreferences {
        Store() {}
        private Map<String,Object> values = new HashMap<>();
        public synchronized String getString(String key, String fallback) {
            check(key);
            String fixed = fixture.FixtureFeed.preference(key);
            return fixed != null ? fixed : (String)values.getOrDefault(key, fallback);
        }
        public synchronized boolean getBoolean(String key, boolean fallback) {
            check(key);
            return (Boolean)values.getOrDefault(key, fallback);
        }
        public synchronized long getLong(String key, long fallback) {
            check(key);
            return (Long)values.getOrDefault(key, fallback);
        }
        public synchronized boolean contains(String key) { check(key); return values.containsKey(key); }
        public synchronized java.util.Set<String> getStringSet(String key, java.util.Set<String> fallback) {
            check(key);
            String fixed = fixture.FixtureFeed.preference(key);
            if (fixed != null) return java.util.Collections.singleton(fixed);
            // This ABI has no set writer. Never silently reinterpret another type.
            if (values.containsKey(key)) throw new ClassCastException();
            return fallback;
        }
        public Editor edit() { return new Changes(this); }
        synchronized void apply(Map<String,Object> changes) {
            Map<String,Object> next = new HashMap<>(values);
            for (Map.Entry<String,Object> e : changes.entrySet()) {
                if (e.getValue() == null) next.remove(e.getKey());
                else next.put(e.getKey(), e.getValue());
            }
            if (next.size() > 64) throw new IllegalStateException();
            int units = 0;
            for (Object value : next.values()) if (value instanceof String) units += ((String)value).length();
            if (units > 32768) throw new IllegalStateException();
            values = next;
        }
    }

    private static final class Changes implements SharedPreferences.Editor {
        private final Store store;
        private final Map<String,Object> changes = new HashMap<>();
        Changes(Store target) { store = target; }
        private synchronized Changes put(String key, Object value) {
            check(key);
            if (changes.size() >= 64 && !changes.containsKey(key)) throw new IllegalStateException();
            changes.put(key,value);
            return this;
        }
        public SharedPreferences.Editor putString(String key, String value) {
            if (value != null && value.length() > fixture.FixtureFeed.preferenceLimit()) throw new IllegalArgumentException();
            return put(key,value);
        }
        public SharedPreferences.Editor remove(String key) { return put(key, null); }
        public SharedPreferences.Editor putLong(String key, long value) { return put(key,value); }
        public SharedPreferences.Editor putBoolean(String key, boolean value) { return put(key,value); }
        public synchronized void apply() { store.apply(changes); changes.clear(); }
    }
}
