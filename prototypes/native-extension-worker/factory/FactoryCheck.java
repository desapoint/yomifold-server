package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import okhttp3.Request;
import java.io.InputStream;
import java.util.*;

public final class FactoryCheck implements java.util.function.BiPredicate<Integer, Request> {
    private static final String COVER = "includes%5B%5D=cover_art";
    private static final String SAFE = "contentRating%5B%5D=safe";
    private static final String SEARCH = "&" + COVER + "&title=Yomifold&" + SAFE;
    private static final String TAGS = "&includedTagsMode=AND&excludedTagsMode=OR";
    private static final String[] PLAN = {
        "/manga?limit=20&offset=0&" + COVER + "&order%5BfollowedCount%5D=desc&hasAvailableChapters=true"
                + "&availableTranslatedLanguage%5B%5D=en&" + SAFE + "&createdAtSince=",
        "/chapter?offset=0&limit=100&translatedLanguage%5B%5D=en&order%5BpublishAt%5D=desc"
                + "&includeFutureUpdates=0&includeFuturePublishAt=0&includeEmptyPages=0&" + SAFE,
        "/manga?" + COVER + "&limit=1&" + SAFE + "&ids%5B%5D=11111111-1111-4111-8111-111111111111",
        "/manga?limit=20&offset=0" + SEARCH + "&order%5Brelevance%5D=desc" + TAGS,
        "/manga?limit=20&offset=20" + SEARCH + "&order%5BlatestUploadedChapter%5D=asc" + TAGS
    };

    public static void start(InputStream input) {
        FixtureFeed.script(input, PLAN);
        FixtureFeed.transcript = new FactoryCheck();
        Map<String, String> values = new HashMap<>();
        values.put("contentRating_en", "safe");
        values.put("contentRatingLevel_en", "safe");
        FixtureFeed.preferences = Collections.unmodifiableMap(values);
    }

    public boolean test(Integer slot, Request request) {
        String url = request.url().toString();
        // Recognise the exact offline transcript. No child header is ever forwarded.
        if (url.length() > 4096 || request.headers().size() != 4
                || !"https://mangadex.org/".equals(request.header("Referer"))
                || !"Android/Yomifold Tachiyomi/Yomifold-compat MangaDex/1.6.9 Keiyoushi".equals(request.header("Extra"))
                || !(slot == 0 ? "max-age=600" : "no-cache").equals(request.header("Cache-Control"))
                || !"gzip, deflate, br, zstd".equals(request.header("Accept-Encoding"))) return false;
        String expected = "https://api.mangadex.org" + PLAN[slot];
        if (slot == 0) return url.startsWith(expected)
                && url.substring(expected.length()).matches("[0-9]{4}-[0-9]{2}-[0-9]{2}T00%3A00%3A00");
        if (slot == 1) {
            if (request.url().queryParameterValues("excludedGroups[]").size() > 64) return false;
            url = url.replaceAll("&excludedGroups%5B%5D=[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}(?=&|$)", "");
        }
        return url.equals(expected);
    }

    public static void offline(Object instance) throws Exception {
        Source source = (Source)instance;
        for (int mode = 0; mode < 4; mode++) {
            StockCheck<MangasPage> reply = new StockCheck<>();
            FilterList filters = source.getFilterList();
            if (mode == 3) for (Object f : filters) if (f instanceof Filter.Sort)
                ((Filter.Sort)f).setState(new Filter.Sort.Selection(1, true));
            reply.finish(mode == 0 ? source.getPopularManga(1, reply)
                : mode == 1 ? source.getLatestUpdates(1, reply)
                : source.getSearchManga(mode - 1, "Yomifold", filters, reply));
            if (reply.result.getMangas().size() != 1) throw new SecurityException();
            SManga manga=reply.result.getMangas().get(0);
            if (!manga.getTitle().equals("Generated sample")) throw new SecurityException();
            if (!"/manga/11111111-1111-4111-8111-111111111111".equals(manga.getUrl())) throw new SecurityException();
        }
    }
}
