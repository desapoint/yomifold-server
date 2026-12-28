package eu.kanade.tachiyomi.source.model;

import java.util.*;

public final class FilterList extends AbstractList<Object> {
    private final List<?> entries;
    public FilterList(Filter<?>... filters) { this(Arrays.asList(filters)); }
    public FilterList() { this(Collections.emptyList()); }
    public FilterList(List<?> filters) {
        if (filters.size() > 128) throw new IllegalArgumentException();
        entries = new ArrayList<>(filters);
    }
    public int size() { return entries.size(); }
    public Object get(int index) { return entries.get(index); }
}
