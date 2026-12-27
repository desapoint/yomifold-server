package eu.kanade.tachiyomi.source.model;

import java.util.List;

public final class MangasPage {
    private final List<SManga> items;
    private final boolean next;
    public MangasPage(List<SManga> items, boolean next) {
        this.items = items;
        this.next = next;
    }
    public List<SManga> getMangas() { return items; }
    public boolean getHasNextPage() { return next; }
}
