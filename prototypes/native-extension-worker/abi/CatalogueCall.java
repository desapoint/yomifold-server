package fixture;

import eu.kanade.tachiyomi.source.CatalogueSource;
import eu.kanade.tachiyomi.source.model.*;
import java.util.HashSet;
import java.util.List;
import kotlin.coroutines.intrinsics.IntrinsicsKt;
import okhttp3.OkHttpClient;

// Both loader paths supply the already selected, verified instance. There is
// deliberately no URL, class name, reflection or transport selection here.
final class CatalogueCall {
    private final CatalogueSource source;

    CatalogueCall(Object instance) {
        if (!(instance instanceof CatalogueSource)) throw new SecurityException();
        source = (CatalogueSource)instance;
    }

    FilterList filters() {
        FilterList list = source.getFilterList();
        if (list == null || list.size() > 128) throw new SecurityException();
        return list;
    }

    MangasPage popular(int page, boolean requireSuspension) throws Exception {
        checkPage(page);
        StockCheck<MangasPage> call = new StockCheck<>();
        return complete(call, source.getPopularManga(page, call), requireSuspension);
    }

    MangasPage latest(int page) throws Exception {
        checkPage(page);
        if (!source.getSupportsLatest()) throw new SecurityException("Latest unavailable");
        StockCheck<MangasPage> call = new StockCheck<>();
        return complete(call, source.getLatestUpdates(page, call), false);
    }

    MangasPage search(int page, String query, FilterList filters) throws Exception {
        checkPage(page);
        if (query == null || query.length() > 256 || filters == null || filters.size() > 128)
            throw new SecurityException();
        StockCheck<MangasPage> call = new StockCheck<>();
        return complete(call, source.getSearchManga(page, query, filters, call), false);
    }

    private static void checkPage(int page) {
        if (page < 1 || page > 2) throw new SecurityException("Page outside qualified range");
    }

    private static MangasPage complete(StockCheck<MangasPage> call, Object value, boolean requireSuspension)
            throws Exception {
        if (requireSuspension) {
            if (value != IntrinsicsKt.getCOROUTINE_SUSPENDED()) throw new SecurityException();
            for (int i = 0; i < 4 && call.result == null; i++) {
                OkHttpClient.dispatch();
                call.drain();
            }
        } else call.finish(value);
        if (call.result == null) throw new SecurityException();
        List<SManga> rows = call.result.getMangas();
        if (rows == null || rows.size() > 20 || (rows.isEmpty() && call.result.getHasNextPage()))
            throw new SecurityException("Invalid catalogue page");
        HashSet<String> identities = new HashSet<>();
        for (SManga row : rows) {
            if (row == null || !valid(row.getUrl(), 2048) || !valid(row.getTitle(), 1024) ||
                    !identities.add(row.getUrl())) throw new SecurityException("Invalid catalogue entry");
        }
        return call.result;
    }

    private static boolean valid(String text, int limit) {
        if (text == null || text.length() > limit || text.trim().isEmpty()) return false;
        for (int i = 0; i < text.length(); i++)
            if (Character.isISOControl(text.charAt(i))) return false;
        return true;
    }
}
