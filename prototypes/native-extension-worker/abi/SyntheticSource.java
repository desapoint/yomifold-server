package org.yomifold.synthetic.fixture;

import java.util.Collections;
import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.Continuation;
import fixture.FixtureFeed;

public final class SyntheticSource implements FixtureFeed.Response, Source, SManga, eu.kanade.tachiyomi.source.SourceFactory {
    private final long id;
    public SyntheticSource() { this(0); }
    private SyntheticSource(long id) { this.id = id; }
    public java.util.List<Source> createSources() {
        return java.util.Arrays.<Source>asList(new SyntheticSource(712345678901234567L),
                new SyntheticSource(-712345678901234567L));
    }
    public long getId() { return id; }
    public String getName() { return "Synthetic"; }
    public String getLang() { return "en"; }
    public String getLanguage() { return getLang(); }
    public boolean getSupportsLatest() { return true; }
    public FilterList getFilterList() { return new FilterList(); }
    public String getUrl() { return "/series/a"; }
    public String getTitle() { return FixtureFeed.read(); }

    private MangasPage results(boolean match) {
        return new MangasPage(match ? Collections.<SManga>singletonList(this) : Collections.<SManga>emptyList(), false);
    }
    public Object getPopularManga(int page, Continuation<? super MangasPage> call) { return results(page == 1); }
    public Object getLatestUpdates(int page, Continuation<? super MangasPage> call) {
        return awaitReply(page, null, call);
    }
    private int requestedPage;
    private String requestedText;
    private Object awaitReply(int page, String text, Continuation<? super MangasPage> call) {
        requestedPage = page;
        requestedText = text;
        return FixtureFeed.defer(this, call);
    }
    public MangasPage onReply() {
        return results(requestedPage == 1 && (requestedText == null || getTitle().equals(requestedText)));
    }
    public Object getSearchManga(int page, String query, FilterList filters, Continuation<? super MangasPage> call) {
        if (!filters.isEmpty()) throw new IllegalArgumentException();
        return awaitReply(page, query, call);
    }
}
