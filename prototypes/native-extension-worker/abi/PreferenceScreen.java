package androidx.preference;

import android.content.Context;

public final class PreferenceScreen extends Preference {
    private final java.util.Map<String, Preference> items = new java.util.LinkedHashMap<>();
    public PreferenceScreen(Context context) { super(context); }
    public boolean addPreference(Preference value) {
        if (value.getContext() != getContext() || value.getKey() == null || items.size() >= 64 ||
                items.putIfAbsent(value.getKey(), value) != null) throw new IllegalArgumentException();
        return true;
    }
}
