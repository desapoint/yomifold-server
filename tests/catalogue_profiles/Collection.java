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
        return new FilterList(new Filter.Select<String>("Season", new String[]{"Spring", "Summer"}, 0),
            new Filter.TriState("Illustrated", 0));
    }
    public Object getLatestUpdates(int p, Continuation<? super MangasPage> c) { return list(p, "Latest"); }
    public Object getPopularManga(int p, Continuation<? super MangasPage> c) { return list(p, "Popular"); }
    public Object getSearchManga(int p, String q, FilterList f, Continuation<? super MangasPage> c) {
        Filter.Select<?> season = (Filter.Select<?>)f.get(0);
        return list(p, q + " " + season.getValues()[season.getState()] + " " + ((Filter.TriState)f.get(1)).getState());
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
