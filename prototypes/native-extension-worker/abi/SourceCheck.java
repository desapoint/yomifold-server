package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;

public final class SourceCheck implements Continuation<MangasPage> {
    public CoroutineContext getContext() { return EmptyCoroutineContext.INSTANCE; }
    public void resumeWith(Object value) { throw new UnsupportedOperationException(); }

    public static String check(Object instance, String title) {
        Source source = (Source)instance;
        if (source.getId() != 712345678901234567L || !"Synthetic".equals(source.getName()) ||
                !"en".equals(source.getLanguage()) || !source.getSupportsLatest()) throw new SecurityException();
        FixtureFeed.title = title;
        SourceCheck call = new SourceCheck();
        MangasPage popular = (MangasPage)source.getPopularManga(1, call);
        MangasPage latest = (MangasPage)source.getLatestUpdates(1, call);
        MangasPage found = (MangasPage)source.getSearchManga(1, title, source.getFilterList(), call);
        MangasPage absent = (MangasPage)source.getSearchManga(1, "absent", source.getFilterList(), call);
        if (popular.getMangas().size() != 1 || latest.getMangas().size() != 1 ||
                found.getMangas().size() != 1 || found.getHasNextPage() || !absent.getMangas().isEmpty())
            throw new SecurityException();
        SManga item = found.getMangas().get(0);
        if (!title.equals(item.getTitle()) || !"/series/a".equals(item.getUrl())) throw new SecurityException();
        return source.getId() + "|" + item.getUrl() + "|" + item.getTitle();
    }
}
