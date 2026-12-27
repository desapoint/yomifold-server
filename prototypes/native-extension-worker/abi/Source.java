package eu.kanade.tachiyomi.source;

import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.Continuation;

// Minimal JVM descriptors for immediate or suspended completion. No coroutine scheduler.
public interface Source {
    long getId();
    String getName();
    String getLang();
    String getLanguage();
    boolean getSupportsLatest();
    FilterList getFilterList();
    Object getPopularManga(int page, Continuation<? super MangasPage> continuation);
    Object getLatestUpdates(int page, Continuation<? super MangasPage> continuation);
    Object getSearchManga(int page, String query, FilterList filters, Continuation<? super MangasPage> continuation);
}
