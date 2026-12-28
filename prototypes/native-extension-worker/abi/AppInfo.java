package eu.kanade.tachiyomi;
public final class AppInfo {
    public static final AppInfo INSTANCE = new AppInfo();
    private AppInfo() {}
    public String getVersionName() { return "Yomifold-compat"; }
}
