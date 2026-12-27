package eu.kanade.tachiyomi.source.online;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import fixture.FixtureFeed;
import kotlin.coroutines.Continuation;
import okhttp3.*;

// Original adapter for the six protected request/parse hooks. No socket client.
public abstract class HttpSource implements Source, FixtureFeed.Response {
    public abstract String getBaseUrl();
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
