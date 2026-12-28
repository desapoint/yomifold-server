package eu.kanade.tachiyomi.source.model;

import kotlin.jvm.internal.DefaultConstructorMarker;

public abstract class Filter<T> {
    private final String name;
    private T state;
    Filter(String name, T state) { this.name = name; this.state = state; }
    public final String getName() { return name; }
    public final T getState() { return state; }
    public final void setState(T value) { state = value; }

    public static class CheckBox extends Filter<Boolean> {
        public CheckBox(String name, boolean value, int mask, DefaultConstructorMarker unused) {
            this(name, (mask & 2) == 0 && value);
        }
        public CheckBox(String name, boolean state) { super(name, state); }
    }
    public static class Text extends Filter<String> {
        public Text(String name, String value) { super(name, value); }
        public Text(String name, String value, int mask, DefaultConstructorMarker unused) {
            this(name, (mask & 2) != 0 ? "" : value);
        }
    }
    public static class Select<V> extends Filter<Integer> {
        private final V[] values;
        public Select(String name, V[] values, int index) {
            super(name, index);
            if (values.length > 512 || index < 0 || index >= values.length) throw new IllegalArgumentException();
            this.values = values.clone();
        }
        public Select(String name, V[] values, int index, int mask, DefaultConstructorMarker unused) {
            this(name, values, (mask & 4) != 0 ? 0 : index);
        }
        public final V[] getValues() { return values.clone(); }
    }
    public static class Group<F> extends Filter<java.util.List<F>> {
        public Group(String name, java.util.List<F> list) {
            super(name,list);
            if (list.size() > 512) throw new IllegalArgumentException();
        }
    }
    public static class Sort extends Filter<Sort.Selection> {
        private final String[] values;
        public Sort(String name, String[] choices, Selection state) {
            super(name,state);
            if (choices.length > 256) throw new IllegalArgumentException();
            values = choices.clone();
        }
        public final String[] getValues() { return values.clone(); }
        public static final class Selection {
            private final int index;
            private final boolean ascending;
            public Selection(int index, boolean ascending) { this.index = index; this.ascending = ascending; }
            public int getIndex() { return index; }
            public boolean getAscending() { return ascending; }
        }
    }
    public static class TriState extends Filter<Integer> {
        public TriState(String name, int state) { super(name, state); }
        public TriState(String name, int state, int mask, DefaultConstructorMarker unused) {
            this(name, (mask & 2) != 0 ? 0 : state);
        }
        public final boolean isIncluded() { return getState() == 1; }
        public final boolean isExcluded() { return getState() == 2; }
    }
    public static class Header extends Filter<Object> {
        public Header(String name) { super(name, null); }
    }
}
