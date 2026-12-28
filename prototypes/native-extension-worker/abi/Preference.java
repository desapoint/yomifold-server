package androidx.preference;

import android.content.Context;

public class Preference {
    public interface OnPreferenceChangeListener {
        boolean onPreferenceChange(Preference preference, Object value);
    }
    private OnPreferenceChangeListener listener;
    public final void setOnPreferenceChangeListener(OnPreferenceChangeListener value) { listener = value; }
    public final boolean callChangeListener(Object value) {
        return listener == null || listener.onPreferenceChange(this, value);
    }
    private final Context context;
    private String key, title, summary;
    private Object defaultValue;
    public Preference(Context context) { this.context = java.util.Objects.requireNonNull(context); }
    public final Context getContext() { return context; }
    public final void setKey(String value) { key = bounded(value, 128); }
    public final String getKey() { return key; }
    public final void setTitle(CharSequence value) { title = bounded(value, 256); }
    public final String getTitle() { return title; }
    public final void setSummary(CharSequence value) { summary = bounded(value, 2048); }
    public final String getSummary() { return summary; }
    public final void setDefaultValue(Object value) {
        if (!(value instanceof Boolean)) throw new IllegalArgumentException();
        defaultValue = value;
    }
    public final Object getDefaultValue() { return defaultValue; }
    private static String bounded(CharSequence value, int limit) {
        if (!(value instanceof String) || value.length() > limit) throw new IllegalArgumentException();
        return (String)value;
    }
    static CharSequence[] checkedEntries(CharSequence[] source) {
        if (source.length > 256) throw new IllegalArgumentException();
        for (CharSequence s : source) if (!(s instanceof String) || s.length() > 256) throw new IllegalArgumentException();
        return source.clone();
    }
}
