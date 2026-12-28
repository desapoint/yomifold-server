package androidx.preference;
public class EditTextPreference extends Preference {
    public EditTextPreference(android.content.Context c) { super(c); }
    public interface OnBindEditTextListener { void onBindEditText(android.widget.EditText edit); }
    public void setOnBindEditTextListener(OnBindEditTextListener listener) {
        throw new UnsupportedOperationException("No Android view");
    }
}
