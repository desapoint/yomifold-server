package eu.kanade.tachiyomi.source.model;

// A source-specific chapter. Never infer access or progress from the number.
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
    Companion Companion = new Companion();
    final class Companion {
        public SChapter create() { return new Value(); }
    }
    final class Stats {
        private final Long views, likes;
        public Stats(Long views, Long likes) { this.views = views; this.likes = likes; }
        public Long getViews() { return views; }
        public Long getLikes() { return likes; }
    }
    final class Thumbnail {
        private final String url;
        private final double aspect;
        public Thumbnail(String url, double aspect) { this.url = url; this.aspect = aspect; }
        public String getUrl() { return url; }
        public double getAspectRatio() { return aspect; }
    }
    String getUrl();
    void setUrl(String value);
    String getName();
    void setName(String value);
    String getNumber();
    void setNumber(String value);
    String getLanguage();
    void setLanguage(String value);
    float getChapter_number();
    void setChapter_number(float value);
    ContentAccess getContentAccess();
    void setContentAccess(ContentAccess value);
    long getDate_upload();
    void setDate_upload(long value);
    boolean getHasMusic();
    void setHasMusic(boolean value);
    kotlinx.serialization.json.JsonObject getMemo();
    void setMemo(kotlinx.serialization.json.JsonObject value);
    String getNote();
    void setNote(String value);
    String getScanlator();
    void setScanlator(String value);
    java.util.List<String> getScanlators();
    void setScanlators(java.util.List<String> value);
    Stats getStats();
    void setStats(Stats value);
    Thumbnail getThumbnail();
    void setThumbnail(Thumbnail value);
    String getVolume();
    void setVolume(String value);
    final class Value implements SChapter {
        private String url;
        public String getUrl() { return url; }
        public void setUrl(String value) { url = value; }
        private String name;
        public String getName() { return name; }
        public void setName(String value) { name = value; }
        private String number;
        public String getNumber() { return number; }
        public void setNumber(String value) { number = value; }
        private String language;
        public String getLanguage() { return language; }
        public void setLanguage(String value) { language = value; }
        private float chapter_number;
        public float getChapter_number() { return chapter_number; }
        public void setChapter_number(float value) { chapter_number = value; }
        private ContentAccess contentAccess;
        public ContentAccess getContentAccess() { return contentAccess; }
        public void setContentAccess(ContentAccess value) { contentAccess = value; }
        private long date_upload;
        public long getDate_upload() { return date_upload; }
        public void setDate_upload(long value) { date_upload = value; }
        private boolean hasMusic;
        public boolean getHasMusic() { return hasMusic; }
        public void setHasMusic(boolean value) { hasMusic = value; }
        private kotlinx.serialization.json.JsonObject memo;
        public kotlinx.serialization.json.JsonObject getMemo() { return memo; }
        public void setMemo(kotlinx.serialization.json.JsonObject value) { memo = value; }
        private String note;
        public String getNote() { return note; }
        public void setNote(String value) { note = value; }
        private String scanlator;
        public String getScanlator() { return scanlator; }
        public void setScanlator(String value) { scanlator = value; }
        private java.util.List<String> scanlators;
        public java.util.List<String> getScanlators() { return scanlators; }
        public void setScanlators(java.util.List<String> value) { scanlators = value; }
        private Stats stats;
        public Stats getStats() { return stats; }
        public void setStats(Stats value) { stats = value; }
        private Thumbnail thumbnail;
        public Thumbnail getThumbnail() { return thumbnail; }
        public void setThumbnail(Thumbnail value) { thumbnail = value; }
        private String volume;
        public String getVolume() { return volume; }
        public void setVolume(String value) { volume = value; }
    }
}
