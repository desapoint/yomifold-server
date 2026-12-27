package eu.kanade.tachiyomi.source.model;

public abstract class Filter<T> {
    private final String name;
    private T state;
    Filter(String name, T state) { this.name = name; this.state = state; }
    public final String getName() { return name; }
    public final T getState() { return state; }
    public final void setState(T value) { state = value; }

    public static class CheckBox extends Filter<Boolean> {
        public CheckBox(String name, boolean state) { super(name, state); }
    }
    public static class Header extends Filter<Object> {
        public Header(String name) { super(name, null); }
    }
}
