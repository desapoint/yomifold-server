package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import okhttp3.Request;
import java.io.*;
import java.security.MessageDigest;
import java.util.*;

public final class BrokerReader implements java.util.function.BiPredicate<Integer, Request> {
    private static String[] plan;
    private static String lang, work, selected;
    private static int pages, version;
    private static final List<String> order = new ArrayList<>();

    private static String id(DataInputStream in) throws IOException {
        UUID value = new UUID(in.readLong(), in.readLong());
        if (value.equals(new UUID(0, 0))) throw new SecurityException();
        return value.toString();
    }

    public static void bind(DataInputStream frame, String language, long source) throws Exception {
        int length = frame.readInt();
        if (length < 80 || length > 16352 - 36) throw new SecurityException("Reader length");
        byte[] digest = new byte[32], body = new byte[length];
        frame.readFully(digest);
        frame.readFully(body);
        if (frame.read() != -1 || !MessageDigest.isEqual(digest, MessageDigest.getInstance("SHA-256").digest(body)))
            throw new SecurityException("Reader integrity");
        DataInputStream input = new DataInputStream(new ByteArrayInputStream(body));
        if (input.readUnsignedByte() != 1 || input.readLong() != source) throw new SecurityException("Reader source");
        lang = language;
        work = id(input);
        selected = id(input);
        version = input.readInt();
        pages = input.readUnsignedByte();
        int count = input.readUnsignedByte();
        if (version < 1 || pages < 1 || pages > 128 || count < 1 || count > 50) throw new SecurityException();
        for (int i = 0; i < count; i++) {
            String chapter = id(input);
            if (order.contains(chapter)) throw new SecurityException();
            order.add(chapter);
        }
        if (!order.contains(selected)) throw new SecurityException("Reader selection");
        // Require exactly three bounded replies before invoking the signed source.
        input.mark(length);
        for (int i = 0; i < 3; i++) {
            int size = input.readInt();
            if (size < 1 || size > 8192 || input.skipBytes(size) != size)
                throw new SecurityException("Reader frame");
        }
        if (input.read() != -1) throw new SecurityException("Trailing reader data");
        input.reset();
        // These are request assertions only. No request, header or URL is forwarded.
        plan = new String[] {
            "/manga?limit=20&offset=0&includes%5B%5D=cover_art&order%5BfollowedCount%5D=desc"
                + "&hasAvailableChapters=true&availableTranslatedLanguage%5B%5D=" + language
                + "&contentRating%5B%5D=safe&createdAtSince=",
            "/manga/" + work + "/feed?includes%5B%5D=scanlation_group&includes%5B%5D=user"
                + "&limit=500&offset=0&order%5Bvolume%5D=desc&order%5Bchapter%5D=desc&includeFuturePublishAt=0"
                + "&translatedLanguage%5B%5D=" + language + "&contentRating%5B%5D=safe"
                + "&contentRating%5B%5D=suggestive&contentRating%5B%5D=erotica&contentRating%5B%5D=pornographic&includeUnavailable=0",
            "/at-home/server/" + selected
        };
        FixtureFeed.script(input, plan);
        FixtureFeed.transcript = new BrokerReader();
        Map<String,String> prefs = new HashMap<>();
        prefs.put("contentRating_" + language,"safe");
        prefs.put("contentRatingLevel_" + language,"safe");
        FixtureFeed.preferences = Collections.unmodifiableMap(prefs);
    }

    public boolean test(Integer slot, Request request) {
        String url = request.url().toString();
        if (slot < 0 || slot >= 3 || url.length() > 4096 || request.headers().size() != 4
                || !"https://mangadex.org/".equals(request.header("Referer"))
                || !"Android/Yomifold Tachiyomi/Yomifold-compat MangaDex/1.6.9 Keiyoushi".equals(request.header("Extra"))
                || !(slot == 0 ? "max-age=600" : "no-cache").equals(request.header("Cache-Control"))
                || !"gzip, deflate, br, zstd".equals(request.header("Accept-Encoding"))) return false;
        String expected = "https://api.mangadex.org" + plan[slot];
        return slot == 0 ? url.startsWith(expected)
                && url.substring(expected.length()).matches("[0-9]{4}-[0-9]{2}-[0-9]{2}T00%3A00%3A00")
                : url.equals(expected);
    }

    public static void read(Object source) throws Exception {
        StockCheck<MangasPage> catalog = new StockCheck<>();
        catalog.finish(((Source)source).getPopularManga(1, catalog));
        SManga item = null;
        for (SManga candidate : catalog.result.getMangas()) {
            if (!("/manga/" + work).equals(candidate.getUrl())) continue;
            if (item != null) throw new SecurityException();
            item = candidate;
        }
        if (item == null) throw new SecurityException();
        List<SChapter> chapters = StockCheck.update(source, item, false, true).getChapters();
        if (chapters.size() != order.size()) throw new SecurityException();
        for (int i = 0; i < chapters.size(); i++)
            if (!("/chapter/" + order.get(i)).equals(chapters.get(i).getUrl())) throw new SecurityException("Reader order");
        SChapter chapter = chapters.get(order.indexOf(selected));
        List<Page> images = StockCheck.manifest(source, chapter);
        if (images.size() != pages) throw new SecurityException();
        StringBuilder report = new StringBuilder("R2\t").append(lang).append('\t').append(item.getUrl())
            .append('\t').append(chapter.getUrl()).append('\t').append(version);
        for (Page page : images) {
            String path = page.getImageUrl();
            if (!path.matches("/data/[0-9a-f]{32}/[a-zA-Z0-9_-]{1,124}\\.jpg")) throw new SecurityException();
            report.append('\t').append(path);
        }
        if (report.length() > 16320) throw new SecurityException();
        System.out.print(report.append('\t').toString());
    }
}
