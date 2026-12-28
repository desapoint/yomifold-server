package androidx.preference;
public class ListPreference extends Preference {
    public ListPreference(android.content.Context c) { super(c); }
    private CharSequence[] labels, values;
    public void setEntries(CharSequence[] entries) { labels = checkedEntries(entries); }
    public void setEntryValues(CharSequence[] entries) { values = checkedEntries(entries); }
    public CharSequence[] getEntryValues() { return values.clone(); }
}
