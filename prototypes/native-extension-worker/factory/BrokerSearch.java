package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import okhttp3.Request;
import java.io.InputStream;
import java.util.*;

public final class BrokerSearch implements java.util.function.BiPredicate<Integer, Request> {
    private static long sourceId;
    private static String query;
    private static int page, statusIndex, order;

    public static void bind(long id, java.io.DataInputStream input, String language) throws java.io.IOException {
        if (input.readUnsignedByte() != 1) throw new SecurityException("Unknown search version");
        page = input.readUnsignedByte();
        statusIndex = input.readUnsignedByte();
        order = input.readUnsignedByte();
        int framing = input.readUnsignedByte();
        int length = input.readUnsignedShort();
        if (page < 1 || page > 2 || statusIndex > 2 || order > 1 || framing > 1 || length < 1 || length > 256)
            throw new SecurityException("Invalid search fields");
        byte[] bytes = new byte[length];
        input.readFully(bytes);
        query = java.nio.charset.StandardCharsets.UTF_8.newDecoder().decode(java.nio.ByteBuffer.wrap(bytes)).toString();
        if (query.trim().isEmpty() || !query.equals(query.trim())) throw new SecurityException("Invalid title");
        for (int i = 0; i < query.length(); i++)
            if (Character.isISOControl(query.charAt(i))) throw new SecurityException("Invalid title");
        FixtureFeed.paired = framing == 1;
        sourceId = id;
        FixtureFeed.script(input, "broker");
        FixtureFeed.transcript = new BrokerSearch();
        Map<String, String> values = new HashMap<>();
        values.put("contentRating_" + language, "safe");
        values.put("contentRatingLevel_" + language, "safe");
        FixtureFeed.preferences = Collections.unmodifiableMap(values);
    }

    private static boolean requestSlot(String url) {
        if (sourceId <= 0) return false;
        try {
            byte[] digest = java.security.MessageDigest.getInstance("SHA-256").digest(
                    ("GET\n" + sourceId + "\n" + url).getBytes(java.nio.charset.StandardCharsets.UTF_8));
            System.out.write(2);
            System.out.write(0);
            System.out.write(digest, 0, digest.length);
            System.out.flush();
            return true;
        } catch (java.security.NoSuchAlgorithmException error) {
            throw new SecurityException(error);
        }
    }

    private static void emit(SManga item, boolean next) {
        String title = Base64.getEncoder().encodeToString(item.getTitle().getBytes(java.nio.charset.StandardCharsets.UTF_8));
        if (title.length() > 512) throw new SecurityException();
        System.out.print(item.getUrl() + "\t" + title + "\t" + (next ? "1" : "0") + "\t");
    }

    public boolean test(Integer slot, Request request) {
        String url = request.url().toString();
        if (url.length() > 4096 || request.headers().size() != 4
                || !"https://mangadex.org/".equals(request.header("Referer"))
                || !"Android/Yomifold Tachiyomi/Yomifold-compat MangaDex/1.6.9 Keiyoushi".equals(request.header("Extra"))
                || !"no-cache".equals(request.header("Cache-Control"))
                || !"gzip, deflate, br, zstd".equals(request.header("Accept-Encoding"))) return false;
        return slot == 0 && requestSlot(url);
    }

    public static void search(Object instance) throws Exception {
        Source source = (Source)instance;
        StockCheck<MangasPage> reply = new StockCheck<>();
        FilterList filters = source.getFilterList();
        if (query == null) throw new SecurityException();
        if (statusIndex != 0) {
            String label = statusIndex == 1 ? "Ongoing" : "Completed";
            Filter.Group<?> status = (Filter.Group<?>)filters.get(5);
            if (!"Status".equals(status.getName())) throw new SecurityException();
            int matches = 0;
            for (Object value : status.getState()) {
                Filter.CheckBox option = (Filter.CheckBox)value;
                if (label.equals(option.getName())) {
                    option.setState(true);
                    matches++;
                }
            }
            if (matches != 1) throw new SecurityException("Changed status filter");
        }
        if (order == 1) {
            Filter.Sort sort = (Filter.Sort)filters.get(6);
            if (!"Chapter uploaded at".equals(sort.getValues()[1])) throw new SecurityException("Changed sort");
            sort.setState(new Filter.Sort.Selection(1, true));
        }
        reply.finish(source.getSearchManga(page, query, filters, reply));
        int count = reply.result.getMangas().size();
        if (count > 20) throw new SecurityException();
        if (count == 0) {
            if (reply.result.getHasNextPage()) throw new SecurityException();
            System.out.print("empty\t");
            return;
        }
        for (SManga item : reply.result.getMangas()) {
            if (!item.getUrl().matches("/manga/[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}"))
                throw new SecurityException();
            emit(item, reply.result.getHasNextPage());
        }
    }
}
