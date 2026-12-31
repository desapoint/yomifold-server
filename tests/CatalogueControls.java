package fixture;

import eu.kanade.tachiyomi.source.CatalogueSource;
import eu.kanade.tachiyomi.source.model.*;
import java.util.*;
import kotlin.coroutines.Continuation;

// Unit controls for admission and result validation, separate from signed APK evidence.
public final class CatalogueControls implements CatalogueSource {
    private boolean latest;
    private int calls;
    private MangasPage response;
    public String getName() { return "Generated"; }
    public long getId() { return 42; }
    public String getLang() { return "en"; }
    public boolean getSupportsLatest() { return latest; }
    public FilterList getFilterList() { return new FilterList(new Filter.CheckBox("Complete", false)); }
    public Object getPopularManga(int page, Continuation<? super MangasPage> reply) {
        calls++;
        return response;
    }
    public Object getLatestUpdates(int page, Continuation<? super MangasPage> reply) {
        calls++;
        return response;
    }
    public Object getSearchManga(int page, String query, FilterList filters, Continuation<? super MangasPage> reply) {
        if (!"sample".equals(query) || page != 2 || !((Filter.CheckBox)filters.get(0)).getState())
            throw new AssertionError();
        calls++;
        return response;
    }
    interface Attempt { void run() throws Exception; }
    private static void deny(Attempt action) throws Exception {
        try { action.run(); } catch (SecurityException expected) { return; }
        throw new AssertionError("Invalid request or page accepted");
    }
    private static SManga row(String key) {
        SManga manga = SManga.Companion.create();
        manga.setUrl(key);
        manga.setTitle("Generated");
        return manga;
    }
    public static void main(String[] args) throws Exception {
        CatalogueControls fixture = new CatalogueControls();
        CatalogueCall catalog = new CatalogueCall(fixture);
        deny(() -> new CatalogueCall(new Object()));
        deny(() -> catalog.popular(0, false));
        deny(() -> catalog.latest(1));
        deny(() -> catalog.search(3, "sample", catalog.filters()));
        if (fixture.calls != 0) throw new AssertionError();
        fixture.latest = true;
        fixture.response = new MangasPage(List.of(row("/b"), row("/a")), true);
        deny(() -> catalog.popular(1, true));
        if (!catalog.latest(1).getHasNextPage()) throw new AssertionError();
        FilterList filters = catalog.filters();
        ((Filter.CheckBox)filters.get(0)).setState(true);
        if (!catalog.search(2, "sample", filters).getMangas().get(0).getUrl().equals("/b"))
            throw new AssertionError();
        fixture.response = new MangasPage(List.of(), true);
        deny(() -> catalog.popular(1, false));
        fixture.response = new MangasPage(List.of(row("/a"), row("/a")), false);
        deny(() -> catalog.popular(1, false));
        fixture.response = new MangasPage(List.of(row("/a\n")), false);
        deny(() -> catalog.popular(1, false));
        List<SManga> large = new ArrayList<>();
        for (int i = 0; i < 21; i++) large.add(row("/" + i));
        fixture.response = new MangasPage(large, false);
        deny(() -> catalog.popular(1, false));
        System.out.println("Catalogue operation, filter, order, page bounds and denial controls passed.");
    }
}
