package okhttp3;

import fixture.FixtureFeed;

// Descriptor-only replacement. Never initialize a connection pool or transport.
public final class OkHttpClient implements Call.Factory {
    public Call newCall(Request request) { return new Slot(request); }

    private static final class Slot implements Call {
        private final Request value;
        private boolean used;
        private volatile boolean cancelled;
        Slot(Request request) { value = request; }
        public Request request() { return value; }
        public synchronized Response execute() throws java.io.IOException {
            if (used) throw new IllegalStateException();
            used = true;
            if (cancelled) throw new java.io.IOException("Cancelled");
            return FixtureFeed.exchange(value);
        }
        public void enqueue(Callback callback) { throw new SecurityException(); }
        public void cancel() { cancelled = true; }
        public synchronized boolean isExecuted() { return used; }
        public boolean isCanceled() { return cancelled; }
        public okio.Timeout timeout() { return okio.Timeout.NONE; }
        public Call clone() { throw new SecurityException(); }
    }
}
