package org.yomifold.collection;
import eu.kanade.tachiyomi.source.*;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.Continuation;
import java.util.*;

public final class Collection implements SourceFactory {
    public List<Source> createSources() { return Arrays.<Source>asList(new Shelf("en"), new Shelf("fr")); }
}
final class Shelf implements CatalogueSource {
    private final String lang;
    Shelf(String lang) { this.lang = lang; }
    public long getId() { return lang.equals("fr") ? 70003 : 70002; }
    public String getName() { return "Harbor"; }
    public String getLang() { return lang; }
    public boolean getSupportsLatest() { return true; }
    public FilterList getFilterList() {
        List<Filter.TriState> tags = new ArrayList<>();
        for (int i = 1; i <= 96; i++) tags.add(new Filter.TriState("Tag " + i, 0));
        return new FilterList(new Filter.Select<String>("Season", new String[]{"Spring", "Summer"}, 0),
            new Filter.Group<Object>("Details", Arrays.<Object>asList(
                new Filter.Group<Object>("Format", Arrays.<Object>asList(new Filter.TriState("Illustrated", 0))))),
            new Filter.Sort("Order", new String[]{"Title", "Year"}, new Filter.Sort.Selection(0, false)),
            new Filter.Group<Filter.TriState>("Theme", tags));
    }
    public Object getLatestUpdates(int p, Continuation<? super MangasPage> c) { return fetch(p, route("latest", p)); }
    public Object getPopularManga(int p, Continuation<? super MangasPage> c) { return list(p, "Popular"); }
    public Object getSearchManga(int p, String q, FilterList f, Continuation<? super MangasPage> c) {
        Filter.Select<?> season = (Filter.Select<?>)f.get(0);
        Filter.Group<?> details = (Filter.Group<?>)f.get(1);
        Filter.Group<?> format = (Filter.Group<?>)details.getState().get(0);
        Filter.Sort.Selection order = ((Filter.Sort)f.get(2)).getState();
        okhttp3.HttpUrl.Builder url = route("search", p).addQueryParameter("q", q);
        option(url, 0, season.getState());
        option(url, 1, ((Filter.TriState)format.getState().get(0)).getState());
        option(url, 2, 2 * order.getIndex() + (order.getAscending() ? 1 : 0));
        int index = 3;
        for (Object tag : ((Filter.Group<?>)f.get(3)).getState())
            option(url, index++, ((Filter.TriState)tag).getState());
        return fetch(p, url);
    }
    private void option(okhttp3.HttpUrl.Builder url, int index, int value) {
        if (value != 0) url.addQueryParameter("filter" + index, Integer.toString(value));
    }
    private okhttp3.HttpUrl.Builder route(String action, int page) {
        return okhttp3.HttpUrl.get("https://harbor.example.org/catalog/" + action).newBuilder()
            .addQueryParameter("page", Integer.toString(page)).addQueryParameter("lang", lang);
    }
    private MangasPage fetch(int page, okhttp3.HttpUrl.Builder url) {
        okhttp3.Request request = new okhttp3.Request.Builder().url(url.build()).build();
        try (okhttp3.Response response = new okhttp3.OkHttpClient().newCall(request).execute()) {
            return list(page, response.body().string());
        } catch (java.io.IOException failure) { throw new IllegalStateException(failure); }
    }
    private MangasPage list(int p, String title) {
        List<SManga> items = new ArrayList<>();
        for (int i = 0; i < 2; i++) {
            SManga item = SManga.Companion.create();
            item.setTitle(lang + " " + title + " " + p + "-" + i);
            item.setUrl("/" + lang + "/" + p + "/" + i);
            items.add(item);
        }
        return new MangasPage(items, p == 1);
    }
}
