package eu.kanade.tachiyomi.source.online;

import eu.kanade.tachiyomi.source.CatalogueSource;
import eu.kanade.tachiyomi.source.model.*;
import fixture.FixtureFeed;
import kotlin.coroutines.Continuation;
import okhttp3.*;

// Original adapter for the six protected request/parse hooks. No socket client.
public abstract class HttpSource implements CatalogueSource, FixtureFeed.Response {
    private eu.kanade.tachiyomi.network.NetworkHelper network;
    protected final eu.kanade.tachiyomi.network.NetworkHelper getNetwork() {
        if (network == null) network = new eu.kanade.tachiyomi.network.NetworkHelper();
        return network;
    }
    public OkHttpClient getClient() { return getNetwork().getClient(); }
    protected Headers.Builder headersBuilder() { return new Headers.Builder(); }
    private final kotlin.Lazy<Headers> headers$delegate = kotlin.LazyKt.lazy(() -> headersBuilder().build());
    public final Headers getHeaders() { return headers$delegate.getValue(); }
    public abstract String getBaseUrl();
    public int getVersionId() { return 1; }
    public long getId() { return generateId(getName(), getLang(), getVersionId()); }

    // Legacy source identity only. Package trust still requires the verified signer and SHA-256.
    protected final long generateId(String name, String language, int version) {
        String identity = name.toLowerCase(java.util.Locale.ROOT) + "/" + language + "/" + version;
        try {
            byte[] digest = java.security.MessageDigest.getInstance("MD5")
                    .digest(identity.getBytes(java.nio.charset.StandardCharsets.UTF_8));
            return java.nio.ByteBuffer.wrap(digest).getLong() & Long.MAX_VALUE;
        } catch (java.security.NoSuchAlgorithmException unavailable) {
            throw new IllegalStateException(unavailable);
        }
    }
    public FilterList getFilterList() { return new FilterList(); }
    protected abstract Request popularMangaRequest(int page);
    protected abstract Request latestUpdatesRequest(int page);
    protected abstract Request searchMangaRequest(int page, String query, FilterList filters);
    protected abstract MangasPage popularMangaParse(Response response);
    protected abstract MangasPage latestUpdatesParse(Response response);
    protected abstract MangasPage searchMangaParse(Response response);

    public Object getPopularManga(int page, Continuation<? super MangasPage> call) {
        return FixtureFeed.start(this, popularMangaRequest(page), call, 1);
    }
    public Object getLatestUpdates(int page, Continuation<? super MangasPage> call) {
        return FixtureFeed.start(this, latestUpdatesRequest(page), call, 2);
    }
    public Object getSearchManga(int page, String query, FilterList filters, Continuation<? super MangasPage> call) {
        return FixtureFeed.start(this, searchMangaRequest(page, query, filters), call, 3);
    }
    public MangasPage onReply(int mode, okhttp3.Response response) {
        switch (mode) {
            case 1: return popularMangaParse(response);
            case 2: return latestUpdatesParse(response);
            case 3: return searchMangaParse(response);
            default: throw new SecurityException();
        }
    }
}
