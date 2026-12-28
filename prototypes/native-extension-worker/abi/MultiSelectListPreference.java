package androidx.preference;
public class MultiSelectListPreference extends Preference {
    public MultiSelectListPreference(android.content.Context c) { super(c); }
    private CharSequence[] labels, values;
    public void setEntries(CharSequence[] entries) { labels = checkedEntries(entries); }
    public void setEntryValues(CharSequence[] entries) { values = checkedEntries(entries); }
    public CharSequence[] getEntryValues() { return values.clone(); }
}
