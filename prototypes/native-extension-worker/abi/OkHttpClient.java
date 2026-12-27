package okhttp3;

import fixture.FixtureFeed;

// Descriptor-only replacement. Never initialize a connection pool or transport.
public final class OkHttpClient implements Call.Factory {
    private final java.util.List<Interceptor> pipeline;
    private final int boundary;
    public OkHttpClient() { pipeline = java.util.Collections.emptyList(); boundary = 0; }
    private OkHttpClient(Builder builder) {
        if (builder.app.size() + builder.network.size() > 16) throw new SecurityException();
        boundary = builder.app.size();
        pipeline = new java.util.ArrayList<>(builder.app);
        pipeline.addAll(builder.network);
    }
    public Builder newBuilder() { return new Builder(pipeline, boundary); }
    public static final class Builder {
        private final java.util.List<Interceptor> app;
        private final java.util.List<Interceptor> network = new java.util.ArrayList<>();
        Builder(java.util.List<Interceptor> initial, int boundary) {
            app = new java.util.ArrayList<>(initial.subList(0, boundary));
            network.addAll(initial.subList(boundary, initial.size()));
        }
        public java.util.List<Interceptor> interceptors() { return app; }
        public java.util.List<Interceptor> networkInterceptors() { return network; }
        public Builder addInterceptor(Interceptor item) { app.add(item); return this; }
        public Builder addNetworkInterceptor(Interceptor item) { network.add(item); return this; }
        public OkHttpClient build() { return new OkHttpClient(this); }
    }
    public Call newCall(Request request) { return new Slot(request, pipeline); }
    private static final class Step implements Interceptor.Chain {
        private final Slot slot;
        private final int index;
        private final Request value;
        private boolean called;
        Step(Slot slot, int index, Request value) {
            this.slot = slot; this.index = index; this.value = value;
        }
        public Request request() { return value; }
        public Connection connection() { return null; }
        public Call call() { return slot; }
        public int connectTimeoutMillis() { return 10000; }
        public int readTimeoutMillis() { return 10000; }
        public int writeTimeoutMillis() { return 10000; }
        public Step withConnectTimeout(int n, java.util.concurrent.TimeUnit u) { throw new SecurityException(); }
        public Step withReadTimeout(int n, java.util.concurrent.TimeUnit u) { throw new SecurityException(); }
        public Step withWriteTimeout(int n, java.util.concurrent.TimeUnit u) { throw new SecurityException(); }
        public Response proceed(Request request) throws java.io.IOException {
            checkOwner();
            if (called || slot.cancelled) throw new java.io.IOException("Inactive call");
            called = true;
            if (index == slot.pipeline.size()) return FixtureFeed.exchange(request);
            return slot.pipeline.get(index).intercept(new Step(slot, index + 1, request));
        }
    }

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
        private final java.util.List<Interceptor> pipeline;
        Slot(Request request, java.util.List<Interceptor> pipeline) { value = request; this.pipeline = pipeline; }
        public Request request() { return value; }
        public synchronized Response execute() throws java.io.IOException {
            checkOwner();
            if (used || queued != null) throw new IllegalStateException();
            used = true;
            if (cancelled) throw new java.io.IOException("Cancelled");
            return new Step(this, 0, value).proceed(value);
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
            try (Response response = new Step(this, 0, value).proceed(value)) {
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
