package org.yomifold.synthetic.fixture;

import java.util.Collections;
import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import okhttp3.Request;
import okhttp3.Response;

public final class SyntheticSource extends eu.kanade.tachiyomi.source.online.HttpSource implements SManga, eu.kanade.tachiyomi.source.SourceFactory {
    private final long id;
    public SyntheticSource() { this(0); }
    private SyntheticSource(long id) { this.id = id; }
    public java.util.List<Source> createSources() {
        return java.util.Arrays.<Source>asList(new SyntheticSource(712345678901234567L),
                new SyntheticSource(-712345678901234567L));
    }
    public long getId() { return id; }
    public String getName() { return "Synthetic"; }
    public String getLang() { return "en"; }
    public String getLanguage() { return getLang(); }
    public boolean getSupportsLatest() { return true; }
    public FilterList getFilterList() { return new FilterList(); }
    public String getUrl() { return "/series/a"; }
    public String getTitle() { return title; }

    private MangasPage results(boolean match) {
        return new MangasPage(match ? Collections.<SManga>singletonList(this) : Collections.<SManga>emptyList(), false);
    }
    private String title;
    private int page;
    private String query;
    public String getBaseUrl() { return "https://fixture.invalid"; }

    private Request build(String path, int number, String text) {
        page = number;
        query = text;
        okhttp3.HttpUrl.Builder url = okhttp3.HttpUrl.get(getBaseUrl()).newBuilder()
                .addPathSegment(path).addQueryParameter("page", Integer.toString(number));
        if (text != null) url.addQueryParameter("q", text);
        return new Request.Builder().url(url.build()).build();
    }
    protected Request popularMangaRequest(int number) { return build("popular", number, null); }
    protected Request latestUpdatesRequest(int number) { return build("latest", number, null); }
    protected Request searchMangaRequest(int number, String text, FilterList filters) {
        if (!filters.isEmpty()) throw new IllegalArgumentException();
        return build("search", number, text);
    }
    private MangasPage parse(Response response) {
        try {
            title = response.body().string();
        } catch (java.io.IOException failure) {
            throw new IllegalStateException(failure);
        }
        return results(page == 1 && (query == null || title.equals(query)));
    }
    protected MangasPage popularMangaParse(Response response) { return parse(response); }
    protected MangasPage latestUpdatesParse(Response response) { return parse(response); }
    protected MangasPage searchMangaParse(Response response) { return parse(response); }
}
