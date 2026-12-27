package eu.kanade.tachiyomi.source.model;

// Metadata fields referenced during discovery. No chapter acquisition methods.
public interface SChapter {
    interface ContentAccess {
        enum Locked implements ContentAccess { INSTANCE }
        enum Open implements ContentAccess { INSTANCE }
        enum Unlocked implements ContentAccess { INSTANCE }
        final class Scheduled implements ContentAccess {
            private final kotlin.time.Instant at;
            public Scheduled(kotlin.time.Instant at) { this.at = at; }
            public kotlin.time.Instant getUnlockAt() { return at; }
        }
    }
    String getUrl();
    void setUrl(String url);
    String getName();
    void setName(String name);
    String getLanguage();
    void setLanguage(String language);
    String getNumber();
    void setNumber(String number);
}
