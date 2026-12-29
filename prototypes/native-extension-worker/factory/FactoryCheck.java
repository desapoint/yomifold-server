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

    private static final String APPROVED = "/manga?limit=20&offset=0&" + COVER + "&title=Ubunchu&"
            + SAFE + "&order%5Brelevance%5D=desc" + TAGS;
    private static boolean live;
    public static boolean preview;
    private static long sourceId;
    private static String query;
    private static int page, statusIndex, order;

    public static void bind(long id, java.io.DataInputStream input) throws java.io.IOException {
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

    private static int first;
    private static int operation = -1;
    private static String[] plan;

    public static void start(InputStream input, boolean approved, String language, String mode, String page) {
        live = approved;
        plan = PLAN.clone();
        if (!mode.isEmpty()) {
            if ("popular".equals(mode) && "1".equals(page)) operation = 0;
            else if ("latest".equals(mode) && "1".equals(page)) operation = 1;
            else if ("ongoing".equals(mode) && ("1".equals(page) || "2".equals(page))) {
                operation = "1".equals(page) ? 2 : 3;
                plan[operation + 1] = "/manga?limit=20&offset=" + (operation == 2 ? 0 : 20)
                        + SEARCH + "&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc" + TAGS;
            } else throw new IllegalArgumentException("Unsupported operation");
            first = operation < 2 ? operation : operation + 1;
            int count = operation == 1 ? 2 : 1;
            plan = Arrays.copyOfRange(plan, first, first + count);
            for (int i = 0; i < plan.length; i++) plan[i] = plan[i].replace("%5D=en", "%5D=" + language);
        }
        FixtureFeed.script(input, live ? new String[]{APPROVED} : plan);
        FixtureFeed.transcript = new FactoryCheck();
        Map<String, String> values = new HashMap<>();
        values.put("contentRating_" + language, "safe");
        values.put("contentRatingLevel_" + language, "safe");
        FixtureFeed.preferences = Collections.unmodifiableMap(values);
    }

    public boolean test(Integer slot, Request request) {
        String url = request.url().toString();
        // Recognise the exact offline transcript. No child header is ever forwarded.
        if (url.length() > 4096 || request.headers().size() != 4
                || !"https://mangadex.org/".equals(request.header("Referer"))
                || !"Android/Yomifold Tachiyomi/Yomifold-compat MangaDex/1.6.9 Keiyoushi".equals(request.header("Extra"))
                || !(!live && first + slot == 0 ? "max-age=600" : "no-cache").equals(request.header("Cache-Control"))
                || !"gzip, deflate, br, zstd".equals(request.header("Accept-Encoding"))) return false;
        if (live) return slot == 0 && (preview ? requestSlot(url) : url.equals("https://api.mangadex.org" + APPROVED));
        String expected = "https://api.mangadex.org" + plan[slot];
        slot += first;
        if (slot == 0) return url.startsWith(expected)
                && url.substring(expected.length()).matches("[0-9]{4}-[0-9]{2}-[0-9]{2}T00%3A00%3A00");
        if (slot == 1) {
            if (request.url().queryParameterValues("excludedGroups[]").size() > 64) return false;
            url = url.replaceAll("&excludedGroups%5B%5D=[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}(?=&|$)", "");
        }
        return url.equals(expected);
    }

    public static void approvedSearch(Object instance) throws Exception {
        Source source = (Source)instance;
        StockCheck<MangasPage> reply = new StockCheck<>();
        FilterList filters = source.getFilterList();
        if (preview && query == null) throw new SecurityException();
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
        if (preview) {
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
            return;
        }
        // Legacy standalone smoke without a host exchange.
        reply.finish(source.getSearchManga(1, "Ubunchu", filters, reply));
        if (reply.result.getMangas().size() != 1 || reply.result.getHasNextPage()) throw new SecurityException();
        SManga item = reply.result.getMangas().get(0);
        if (!"Ubunchu!".equals(item.getTitle()) ||
                !"/manga/a6bfedbc-9846-4a97-9fcb-77a426d978e6".equals(item.getUrl())) throw new SecurityException();
    }

    public static void offline(Object instance) throws Exception {
        Source source = (Source)instance;
        for (int mode = 0; mode < 4; mode++) {
            if (operation >= 0 && mode != operation) continue;
            StockCheck<MangasPage> reply = new StockCheck<>();
            FilterList filters = source.getFilterList();
            if (operation >= 2) {
                Filter.Group<?> status = (Filter.Group<?>)filters.get(5);
                Filter.CheckBox ongoing = (Filter.CheckBox)status.getState().get(0);
                if (!"Status".equals(status.getName()) || !"Ongoing".equals(ongoing.getName()))
                    throw new SecurityException("Changed status filter");
                ongoing.setState(true);
            }
            if (mode == 3 || operation == 2) {
                Filter.Sort sort = (Filter.Sort)filters.get(6);
                if (!"Chapter uploaded at".equals(sort.getValues()[1])) throw new SecurityException("Changed sort");
                sort.setState(new Filter.Sort.Selection(1, true));
            }
            reply.finish(mode == 0 ? source.getPopularManga(1, reply)
                : mode == 1 ? source.getLatestUpdates(1, reply)
                : source.getSearchManga(mode - 1, "Yomifold", filters, reply));
            if (reply.result.getMangas().size() != 1) throw new SecurityException();
            if (mode >= 2 && reply.result.getHasNextPage() != (mode == 2)) throw new SecurityException();
            SManga manga = reply.result.getMangas().get(0);
            if (mode == 3) {
                if (!"Second page".equals(manga.getTitle()) ||
                        !"/manga/22222222-2222-4222-8222-222222222222".equals(manga.getUrl()))
                    throw new SecurityException();
            } else if (!manga.getTitle().equals("Generated sample") ||
                    !"/manga/11111111-1111-4111-8111-111111111111".equals(manga.getUrl())) throw new SecurityException();
            if (preview) emit(manga, reply.result.getHasNextPage());
            else if (operation >= 0) System.out.print(manga.getUrl() + ":" + reply.result.getHasNextPage() + ":");
        }
    }
}
