package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;
import okhttp3.OkHttpClient;

public final class StockCheck<T> implements Continuation<T> {
    private T result;
    private final WorkerDispatcher dispatcher = new WorkerDispatcher();
    public CoroutineContext getContext() { return dispatcher; }
    @SuppressWarnings("unchecked")
    public void resumeWith(Object value) {
        if (result != null) throw new SecurityException();
        kotlin.ResultKt.throwOnFailure(value);
        result = (T)value;
    }
    public static String check(Object instance, java.io.InputStream input, boolean browse) throws Exception {
        if (!browse) {
            WorkerDispatcher bounded = new WorkerDispatcher();
            for (int i = 0; i < 8; i++) bounded.dispatch(EmptyCoroutineContext.INSTANCE, () -> {});
            try {
                bounded.dispatch(EmptyCoroutineContext.INSTANCE, () -> {});
                throw new AssertionError("Queue limit ignored");
            } catch (SecurityException denied) { }
            bounded.drain();
        }
        Source source = (Source)instance;
        StockCheck<MangasPage> reply = new StockCheck<>();
        String base = "https://www.peppercarrot.com/0_sources/";
        String updated = base + "last_updated.txt";
        FixtureFeed.script(input, updated, base + "episodes.json",
                "https://framagit.org/search?project_id=76196&search=core/mod-header.php:4",
                base + "langs.json", updated, updated);
        if (!browse) {
            try {
                new OkHttpClient().newCall(new okhttp3.Request.Builder().url("https://other.invalid/").build()).execute();
                throw new AssertionError("Unplanned URL accepted");
            } catch (SecurityException denied) { }
        }
        Object page = source.getPopularManga(1, reply);
        if (page != kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED()) throw new SecurityException();
        for (int i=0; i<4 && reply.result == null; i++) { OkHttpClient.dispatch(); reply.dispatcher.drain(); }
        if (reply.result == null || reply.result.getMangas().isEmpty()) throw new SecurityException();
        SManga item = reply.result.getMangas().get(0);
        if (reply.result.getMangas().size() != 13 || !"Pepper&Carrot".equals(item.getTitle()) ||
                !"en".equals(item.getUrl()) || source.getSupportsLatest()) throw new SecurityException();
        FilterList filters = source.getFilterList();
        for (Object filter : filters) if (filter instanceof Filter.CheckBox) {
            Filter.CheckBox box = (Filter.CheckBox)filter;
            box.setState(box.getName().startsWith("French") || box.getName().startsWith("Français"));
        }
        StockCheck<MangasPage> search = new StockCheck<>();
        search.finish(source.getSearchManga(1, "", filters, search));
        SManga french = search.result.getMangas().get(0);
        if (!"Pepper&Carrot (FR)".equals(french.getTitle()) || !"fr".equals(french.getUrl()))
            throw new SecurityException();
        StockCheck<SMangaUpdate> details = new StockCheck<>();
        details.finish(instance.getClass().getMethod("getMangaUpdate", SManga.class, java.util.List.class,
                boolean.class, boolean.class, Continuation.class)
                .invoke(instance, french, java.util.Collections.emptyList(), true, false, details));
        if (!french.getTitle().equals(details.result.getManga().getTitle()) ||
                !french.getUrl().equals(details.result.getManga().getUrl()) ||
                !details.result.getChapters().isEmpty()) throw new SecurityException();
        if (!browse) {
            try {
                source.getSearchManga(1, "example", filters, new StockCheck<MangasPage>());
                throw new AssertionError("Unexpected text search");
            } catch (Exception unsupported) {
                if (!"No search".equals(unsupported.getMessage())) throw unsupported;
            }
        }
        SManga updatedItem = details.result.getManga();
        return "V1\t" + item.getUrl() + "\t" + item.getTitle() + "\t" +
                updatedItem.getUrl() + "\t" + updatedItem.getTitle();
    }

    private void finish(Object value) throws Exception {
        if (value == kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED()) {
            dispatcher.drain();
            if (result == null) OkHttpClient.dispatch();
            dispatcher.drain();
        }
        else resumeWith(value);
        if (result == null) throw new SecurityException();
    }
}
