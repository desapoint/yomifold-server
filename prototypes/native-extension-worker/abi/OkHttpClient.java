package okhttp3;

import fixture.FixtureFeed;

// Descriptor-only replacement. Never initialize a connection pool or transport.
public final class OkHttpClient implements Call.Factory {
    public Call newCall(Request request) { return new Slot(request); }

    // Single owner thread. Dispatch only after the source returns suspended.
    private static final Thread owner = Thread.currentThread();
    private static Slot queued;
    private static void checkOwner() {
        if (Thread.currentThread() != owner) throw new SecurityException();
    }
    public static void dispatch() throws java.io.IOException {
        checkOwner();
        Slot slot = queued;
        if (slot == null) throw new IllegalStateException();
        queued = null;
        slot.deliver();
    }

    private static final class Slot implements Call {
        private final Request value;
        private boolean used;
        private volatile boolean cancelled;
        Slot(Request request) { value = request; }
        public Request request() { return value; }
        public synchronized Response execute() throws java.io.IOException {
            checkOwner();
            if (used || queued != null) throw new IllegalStateException();
            used = true;
            if (cancelled) throw new java.io.IOException("Cancelled");
            return FixtureFeed.exchange(value);
        }
        private Callback callback;
        public synchronized void enqueue(Callback target) {
            if (used || queued != null) throw new IllegalStateException();
            checkOwner();
            if (target == null) throw new NullPointerException();
            used = true;
            callback = target;
            queued = this;
        }
        private void deliver() throws java.io.IOException {
            if (cancelled) {
                callback.onFailure(this, new java.io.IOException("Cancelled"));
                return;
            }
            try (Response response = FixtureFeed.exchange(value)) {
                if (cancelled) callback.onFailure(this, new java.io.IOException("Cancelled"));
                else callback.onResponse(this, response);
            }
        }
        public void cancel() { cancelled = true; }
        public synchronized boolean isExecuted() { return used; }
        public boolean isCanceled() { return cancelled; }
        public okio.Timeout timeout() { return okio.Timeout.NONE; }
        public Call clone() { throw new SecurityException(); }
    }
}
