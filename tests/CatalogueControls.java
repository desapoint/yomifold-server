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
    private FilterList definition = new FilterList(new Filter.CheckBox("Complete", false));
    public FilterList getFilterList() { return definition; }
    private void rejectTree(Object... elements) throws Exception {
        definition = new FilterList(Arrays.asList(elements));
        deny(() -> CatalogueProfile.run(this, new java.io.DataInputStream(new java.io.ByteArrayInputStream(new byte[9]))));
    }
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
        CatalogueControls invalid = new CatalogueControls();
        invalid.rejectTree(new Filter.Sort("Order", new String[]{"Title"}, new Filter.Sort.Selection(1, false)));
        invalid.rejectTree(new Filter.Sort("Order", new String[]{"Year", "Year"}, new Filter.Sort.Selection(0, true)));
        invalid.rejectTree(new Filter.CheckBox("Parent / Child", false));
        invalid.rejectTree(new Filter.CheckBox("Same", false), new Filter.CheckBox("Same", true));
        List<Object> cycle = new ArrayList<>();
        cycle.add(new Filter.Group<Object>("Loop", cycle));
        invalid.rejectTree(cycle.get(0));
        Object nested = new Filter.CheckBox("Nested", false);
        for (int i = 0; i < 4; i++) nested = new Filter.Group<Object>("Group", Collections.singletonList(nested));
        invalid.rejectTree(nested);
        List<Object> oversized = new ArrayList<>();
        for (int i = 0; i < 129; i++) oversized.add(new Filter.CheckBox("F" + i, false));
        invalid.rejectTree(new Filter.Group<Object>("G", oversized));
        List<Object> verbose = new ArrayList<>();
        for (int i = 0; i < 20; i++) verbose.add(new Filter.CheckBox("Label".repeat(40) + i, false));
        invalid.rejectTree(new Filter.Group<Object>("G", verbose));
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
