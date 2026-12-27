package org.yomifold.synthetic.fixture;

import java.util.Collections;
import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import okhttp3.Request;
import okhttp3.Response;

public final class SyntheticSource implements eu.kanade.tachiyomi.source.SourceFactory {
    public void exercisePreferences(android.content.Context context, String name) {
        android.content.SharedPreferences prefs = context.getSharedPreferences(name, android.content.Context.MODE_PRIVATE);
        if (!prefs.getBoolean("enabled",true) || prefs.getLong("age",0) != 0 ||
                prefs.getString("label",null) != null) throw new IllegalStateException();
        android.content.SharedPreferences.Editor editor = prefs.edit().putString("label", "ok")
                .putBoolean("enabled",false).putLong("age",19);
        if (prefs.getString("label",null) != null) throw new IllegalStateException();
        editor.apply();
        if (prefs.getBoolean("enabled",true) || prefs.getLong("age",0) != 19 ||
                !"ok".equals(context.getSharedPreferences(name,0).getString("label",null)))
            throw new IllegalStateException();
    }

    public java.util.List<Source> createSources() {
        return java.util.Arrays.<Source>asList(new ReferenceCatalogue(0L),
                new ReferenceCatalogue(-712345678901234567L));
    }
}

final class ReferenceCatalogue extends eu.kanade.tachiyomi.source.online.HttpSource {
    private final long id;
    ReferenceCatalogue(long id) { this.id = id; }
    public long getId() { return id == 0 ? super.getId() : id; }
    public String getName() { return "Synthetic"; }
    public String getLang() { return "en"; }
    public boolean getSupportsLatest() { return true; }
    private MangasPage results(boolean match) {
        SManga item = SManga.Companion.create();
        item.setUrl("/series/a");
        item.setTitle(title);
        item.setAuthor("Generated author");
        item.setArtist("Generated artist");
        item.setDescription("Generated description: " + title);
        item.setThumbnail_url("/art/" + title + ".png");
        item.setStatus(1);
        item.setGenre("Test");
        item.setInitialized(true);
        return new MangasPage(match ? Collections.singletonList(item) : Collections.<SManga>emptyList(), false);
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
    @Override public Object getPopularManga(int number,
            kotlin.coroutines.Continuation<? super MangasPage> call) {
        if (getHeaders().size() != 0 || getNetwork().getClient() != getClient()) throw new IllegalStateException();
        okhttp3.Call one = getClient().newCall(popularMangaRequest(number));
        try (Response response = one.execute()) {
            if (!one.isExecuted()) throw new IllegalStateException();
            return popularMangaParse(response);
        } catch (java.io.IOException failure) { throw new IllegalStateException(failure); }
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
