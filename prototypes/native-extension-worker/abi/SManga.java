package eu.kanade.tachiyomi.source.model;

// Discovery-only model. The field and nested class are both part of the Kotlin ABI.
public interface SManga extends java.io.Serializable {
    Companion Companion = new Companion();
    final class Companion {
        Companion() {}
        public SManga create() { return new Entry(); }
    }

    String getAuthor();
    void setAuthor(String value);
    String getArtist();
    void setArtist(String value);
    String getDescription();
    void setDescription(String value);
    String getThumbnail_url();
    void setThumbnail_url(String value);
    int getStatus();
    void setStatus(int value);
    String getGenre();
    void setGenre(String value);
    boolean getInitialized();
    void setInitialized(boolean value);
    String getUrl();
    String getTitle();
    void setUrl(String url);
    void setTitle(String title);

    final class Entry implements SManga {
        private String author;
        public String getAuthor() { return author; }
        public void setAuthor(String value) { author = value; }
        private String artist;
        public String getArtist() { return artist; }
        public void setArtist(String value) { artist = value; }
        private String description;
        public String getDescription() { return description; }
        public void setDescription(String value) { description = value; }
        private String thumbnail_url;
        public String getThumbnail_url() { return thumbnail_url; }
        public void setThumbnail_url(String value) { thumbnail_url = value; }
        private int status;
        public int getStatus() { return status; }
        public void setStatus(int value) { status = value; }
        private String genre;
        public String getGenre() { return genre; }
        public void setGenre(String value) { genre = value; }
        private boolean initialized;
        public boolean getInitialized() { return initialized; }
        public void setInitialized(boolean value) { initialized = value; }
        private String url;
        private String title;
        public String getUrl() { return url; }
        public String getTitle() { return title; }
        public void setUrl(String value) { url = value; }
        public void setTitle(String value) { title = value; }
    }
}
