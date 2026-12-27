package eu.kanade.tachiyomi.source.model;

// Discovery-only model. The field and nested class are both part of the Kotlin ABI.
public interface SManga extends java.io.Serializable {
    enum ContentRating { Everyone, Teen, Mature, Adults }
    enum ReadingMode { RightToLeft, LeftToRight, LongStrip }
    enum Tracker { AniList, AnimePlanet, Bangumi, Comick, Hikka, Kitsu, MangaBaka, MangaUpdates, MyAnimeList, NovelUpdates, Shikimori }
    final class Stats {
        private final Long views;
        private final Long likes;
        private final Long followers;
        public Stats(Long views, Long likes, Long followers) {
            this.views = views;
            this.likes = likes;
            this.followers = followers;
        }
        public Long getViews() { return views; }
        public Long getLikes() { return likes; }
        public Long getFollowers() { return followers; }
    }
    final class Rating {
        private final int score;
        private final Integer votes;
        public Rating(int score, Integer votes) {
            this.score = score;
            this.votes = votes;
        }
        public int getScore() { return score; }
        public Integer getVotes() { return votes; }
    }
    final class ExternalLink {
        private final String label;
        private final String url;
        private final String language;
        public ExternalLink(String label, String url, String language) {
            this.label = label;
            this.url = url;
            this.language = language;
        }
        public String getLabel() { return label; }
        public String getUrl() { return url; }
        public String getLanguage() { return language; }
    }
    final class ExtraInfo {
        private final String label;
        private final String value;
        public ExtraInfo(String label, String value) {
            this.label = label;
            this.value = value;
        }
        public String getLabel() { return label; }
        public String getValue() { return value; }
    }
    String getBanner();
    void setBanner(String value);
    String getLanguage();
    void setLanguage(String value);
    String getOriginalLanguage();
    void setOriginalLanguage(String value);
    java.util.List<String> getAltTitles();
    void setAltTitles(java.util.List<String> value);
    java.util.List<String> getGenres();
    void setGenres(java.util.List<String> value);
    java.util.List<ExternalLink> getExternalLinks();
    void setExternalLinks(java.util.List<ExternalLink> value);
    java.util.List<ExtraInfo> getExtraInfo();
    void setExtraInfo(java.util.List<ExtraInfo> value);
    java.util.Map<Tracker,String> getTrackers();
    void setTrackers(java.util.Map<Tracker,String> value);
    ContentRating getContentRating();
    void setContentRating(ContentRating value);
    ReadingMode getReadingMode();
    void setReadingMode(ReadingMode value);
    Stats getStats();
    void setStats(Stats value);
    Rating getRating();
    void setRating(Rating value);
    UpdateStrategy getUpdate_strategy();
    void setUpdate_strategy(UpdateStrategy value);
    kotlinx.serialization.json.JsonObject getMemo();
    void setMemo(kotlinx.serialization.json.JsonObject value);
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
        private String banner;
        public String getBanner() { return banner; }
        public void setBanner(String value) { banner = value; }
        private String language;
        public String getLanguage() { return language; }
        public void setLanguage(String value) { language = value; }
        private String originalLanguage;
        public String getOriginalLanguage() { return originalLanguage; }
        public void setOriginalLanguage(String value) { originalLanguage = value; }
        private java.util.List<String> altTitles;
        public java.util.List<String> getAltTitles() { return altTitles; }
        public void setAltTitles(java.util.List<String> value) { altTitles = value; }
        private java.util.List<String> genres;
        public java.util.List<String> getGenres() { return genres; }
        public void setGenres(java.util.List<String> value) { genres = value; }
        private java.util.List<ExternalLink> externalLinks;
        public java.util.List<ExternalLink> getExternalLinks() { return externalLinks; }
        public void setExternalLinks(java.util.List<ExternalLink> value) { externalLinks = value; }
        private java.util.List<ExtraInfo> extraInfo;
        public java.util.List<ExtraInfo> getExtraInfo() { return extraInfo; }
        public void setExtraInfo(java.util.List<ExtraInfo> value) { extraInfo = value; }
        private java.util.Map<Tracker,String> trackers;
        public java.util.Map<Tracker,String> getTrackers() { return trackers; }
        public void setTrackers(java.util.Map<Tracker,String> value) { trackers = value; }
        private ContentRating contentRating;
        public ContentRating getContentRating() { return contentRating; }
        public void setContentRating(ContentRating value) { contentRating = value; }
        private ReadingMode readingMode;
        public ReadingMode getReadingMode() { return readingMode; }
        public void setReadingMode(ReadingMode value) { readingMode = value; }
        private Stats stats;
        public Stats getStats() { return stats; }
        public void setStats(Stats value) { stats = value; }
        private Rating rating;
        public Rating getRating() { return rating; }
        public void setRating(Rating value) { rating = value; }
        private UpdateStrategy update_strategy;
        public UpdateStrategy getUpdate_strategy() { return update_strategy; }
        public void setUpdate_strategy(UpdateStrategy value) { update_strategy = value; }
        private kotlinx.serialization.json.JsonObject memo;
        public kotlinx.serialization.json.JsonObject getMemo() { return memo; }
        public void setMemo(kotlinx.serialization.json.JsonObject value) { memo = value; }
    }
}
