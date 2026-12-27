package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;

public final class SourceCheck implements Continuation<MangasPage> {
    public CoroutineContext getContext() { return EmptyCoroutineContext.INSTANCE; }
    public void resumeWith(Object value) { throw new UnsupportedOperationException(); }

    public static String check(Object instance, String title, long id, int mode, int page, String query) {
        Source source = null;
        for (Source candidate : ((eu.kanade.tachiyomi.source.SourceFactory)instance).createSources()) {
            if (candidate.getId() != id) continue;
            if (source != null) throw new SecurityException();
            source = candidate;
        }
        if (source == null || !"Synthetic".equals(source.getName()) ||
                !"en".equals(source.getLanguage()) || !source.getSupportsLatest()) throw new SecurityException();
        FixtureFeed.title = title;
        SourceCheck call = new SourceCheck();
        MangasPage result;
        switch (mode) {
            case 1: result = (MangasPage)source.getPopularManga(page, call); break;
            case 2: result = (MangasPage)source.getLatestUpdates(page, call); break;
            case 3: result = (MangasPage)source.getSearchManga(page, query, source.getFilterList(), call); break;
            default: throw new SecurityException();
        }
        if (result.getHasNextPage() || result.getMangas().size() > 1) throw new SecurityException();
        if (result.getMangas().isEmpty()) return source.getId() + "|empty";
        SManga item = result.getMangas().get(0);
        if (!title.equals(item.getTitle()) || !"/series/a".equals(item.getUrl())) throw new SecurityException();
        return source.getId() + "|" + item.getUrl() + "|" + item.getTitle();
    }
}
