package eu.kanade.tachiyomi.source.model;

public final class Page {
    private final int index;
    private final String url, imageUrl;
    private String musicKey;
    public Page(int index, String url, String imageUrl, android.net.Uri uri) {
        if (uri != null) throw new SecurityException();
        this.index = index;
        this.url = url;
        this.imageUrl = imageUrl;
    }
    public int getIndex() { return index; }
    public String getUrl() { return url; }
    public String getImageUrl() { return imageUrl; }
    public String getMusicKey() { return musicKey; }
    public void setMusicKey(String value) { musicKey = value; }
}
