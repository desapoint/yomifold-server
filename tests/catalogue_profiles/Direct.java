package org.yomifold.direct;
import eu.kanade.tachiyomi.source.CatalogueSource;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.Continuation;
import java.util.*;

public final class Direct implements CatalogueSource {
    public long getId() { return 70001; }
    public String getName() { return "Valley"; }
    public String getLang() { return "en"; }
    public boolean getSupportsLatest() { return false; }
    public FilterList getFilterList() { return new FilterList(new Filter.CheckBox("Finished", false)); }
    public Object getLatestUpdates(int page, Continuation<? super MangasPage> c) { throw new AssertionError(); }
    public Object getPopularManga(int page, Continuation<? super MangasPage> c) {
        okhttp3.Request request = new okhttp3.Request.Builder()
            .url("https://catalogue.example.org/popular?page=" + page).build();
        try (okhttp3.Response response = new okhttp3.OkHttpClient().newCall(request).execute()) {
            return list(page, response.body().string());
        } catch (java.io.IOException failure) { throw new IllegalStateException(failure); }
    }
    public Object getSearchManga(int page, String q, FilterList f, Continuation<? super MangasPage> c) {
        return list(page, q + (((Filter.CheckBox)f.get(0)).getState() ? " finished" : " open"));
    }
    private MangasPage list(int page, String title) {
        SManga item = SManga.Companion.create();
        item.setTitle("Valley " + title + " " + page);
        item.setUrl("/valley/" + page);
        return new MangasPage(Collections.singletonList(item), page == 1);
    }
}
