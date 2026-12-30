package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;
import okhttp3.OkHttpClient;

public final class StockCheck<T> implements Continuation<T> {
    T result;
    private final WorkerDispatcher dispatcher = new WorkerDispatcher();
    public CoroutineContext getContext() { return dispatcher; }
    @SuppressWarnings("unchecked")
    public void resumeWith(Object value) {
        if (result != null) throw new SecurityException();
        kotlin.ResultKt.throwOnFailure(value);
        result = (T)value;
    }
    public static String check(Object instance, java.io.InputStream input, boolean browse, boolean reading) throws Exception {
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
        String[] plan = { updated, base + "episodes.json",
                "https://framagit.org/search?project_id=76196&search=core/mod-header.php:4",
                base + "langs.json", updated, updated };
        String language = "fr";
        String chapter = "";
        if (reading) {
            java.io.DataInputStream request = new java.io.DataInputStream(input);
            int code = request.readUnsignedByte();
            if (code != 1 && code != 2) throw new SecurityException();
            language = code == 1 ? "en" : "fr";
            int size = request.readUnsignedByte();
            byte[] path = new byte[size];
            request.readFully(path);
            chapter = new String(path, java.nio.charset.StandardCharsets.US_ASCII);
            if (size != 0 && !chapter.matches("/" + language + "/webcomic/ep[0-9]{2}_[A-Za-z0-9-]{1,96}\\.html"))
                throw new SecurityException();
            plan = java.util.Arrays.copyOf(plan, size == 0 ? 7 : 8);
            plan[6] = "https://www.peppercarrot.com/" + language + "/webcomics/peppercarrot.html";
            if (size != 0) plan[7] = "https://www.peppercarrot.com" + chapter;
        }
        FixtureFeed.script(input, plan);
        if (!browse) {
            try {
                new OkHttpClient().newCall(new okhttp3.Request.Builder().url("https://other.invalid/").build()).execute();
                throw new AssertionError("Unplanned URL accepted");
            } catch (SecurityException denied) { }
        }
        Object popular = source.getPopularManga(1, reply);
        if (popular != kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED()) throw new SecurityException();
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
        SManga selected = language.equals("en") ? item : french;
        SMangaUpdate details = update(instance, selected, true, reading);
        if (reading) {
            java.util.List<SChapter> rows = details.getChapters();
            StringBuilder output = new StringBuilder("C1");
            SChapter match = null;
            for (SChapter row : rows) {
                if (row.getContentAccess() != SChapter.ContentAccess.Open.INSTANCE) continue;
                String path = row.getUrl();
                if (!path.matches("/" + language + "/webcomic/ep[0-9]{2}_[A-Za-z0-9-]{1,96}\\.html")) continue;
                String title = row.getName();
                if (title.trim().isEmpty() || title.length() > 256) throw new SecurityException();
                output.append('\t').append(path).append('\t').append(java.util.Base64.getEncoder()
                        .encodeToString(title.getBytes(java.nio.charset.StandardCharsets.UTF_8)));
                if (path.equals(chapter)) {
                    if (match != null) throw new SecurityException();
                    match = row;
                }
            }
            if (chapter.isEmpty()) return output.toString();
            if (match == null) throw new SecurityException();
            output = new StringBuilder("P1");
            for (Page page : manifest(instance, match)) output.append('\t').append(page.getImageUrl());
            return output.toString();
        }
        if (!browse) {
            try {
                source.getSearchManga(1, "example", filters, new StockCheck<MangasPage>());
                throw new AssertionError("Unexpected text search");
            } catch (Exception unsupported) {
                if (!"No search".equals(unsupported.getMessage())) throw unsupported;
            }
        }
        SManga updatedItem = details.getManga();
        return "V1\t" + item.getUrl() + "\t" + item.getTitle() + "\t" +
                updatedItem.getUrl() + "\t" + updatedItem.getTitle();
    }

    // Shared source ABI. The caller authorizes the operation, allowed requests
    // and exact paths separately. A returned locator is never network authority.
    static SMangaUpdate update(Object source, SManga selected, boolean details, boolean chapters) throws Exception {
        String key = selected.getUrl(), title = selected.getTitle();
        StockCheck<SMangaUpdate> reply = new StockCheck<>();
        reply.finish(source.getClass().getMethod("getMangaUpdate", SManga.class, java.util.List.class,
                boolean.class, boolean.class, Continuation.class)
                .invoke(source, selected, java.util.Collections.emptyList(), details, chapters, reply));
        SMangaUpdate result = reply.result;
        if (!key.equals(result.getManga().getUrl()) || !title.equals(result.getManga().getTitle()) ||
                chapters == result.getChapters().isEmpty() || result.getChapters().size() > 100)
            throw new SecurityException("Unexpected source update");
        return result;
    }

    static java.util.List<Page> manifest(Object source, SChapter chapter) throws Exception {
        if (chapter.getContentAccess() != SChapter.ContentAccess.Open.INSTANCE) throw new SecurityException();
        StockCheck<java.util.List<Page>> reply = new StockCheck<>();
        reply.finish(source.getClass().getMethod("getPageList", SChapter.class, Continuation.class)
                .invoke(source, chapter, reply));
        if (reply.result.isEmpty() || reply.result.size() > 128) throw new SecurityException();
        int index = 0;
        java.util.Set<String> locators = new java.util.HashSet<>();
        for (Page page : reply.result) {
            String image = page.getImageUrl();
            if (page.getIndex() != index++ || image == null || image.isEmpty() || image.length() > 256 ||
                    !locators.add(image)) throw new SecurityException();
            for (int i = 0; i < image.length(); i++)
                if (Character.isISOControl(image.charAt(i))) throw new SecurityException();
        }
        return reply.result;
    }

    void finish(Object value) throws Exception {
        if (value == kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED()) {
            for (int i = 0; i < 6 && result == null; i++) {
                dispatcher.drain();
                if (result == null) OkHttpClient.dispatch();
            }
        }
        else resumeWith(value);
        if (result == null) throw new SecurityException();
    }
}
