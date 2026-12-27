package eu.kanade.tachiyomi.source.model;

// Discovery-only model. The field and nested class are both part of the Kotlin ABI.
public interface SManga extends java.io.Serializable {
    Companion Companion = new Companion();
    final class Companion {
        Companion() {}
        public SManga create() { return new Entry(); }
    }

    String getUrl();
    String getTitle();
    void setUrl(String url);
    void setTitle(String title);

    final class Entry implements SManga {
        private String url;
        private String title;
        public String getUrl() { return url; }
        public String getTitle() { return title; }
        public void setUrl(String value) { url = value; }
        public void setTitle(String value) { title = value; }
    }
}
