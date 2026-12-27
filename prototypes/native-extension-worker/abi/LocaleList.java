package android.os;

public final class LocaleList {
    public static LocaleList getDefault() { return new LocaleList(); }
    public int size() { return 1; }
    public java.util.Locale get(int index) {
        if (index != 0) throw new IndexOutOfBoundsException();
        return java.util.Locale.getDefault();
    }
}
