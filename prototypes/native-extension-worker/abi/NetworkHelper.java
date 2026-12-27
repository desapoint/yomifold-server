package eu.kanade.tachiyomi.network;

import okhttp3.OkHttpClient;

// Host mediation is the only implementation of execute(). Never use OkHttp's socket transport.
public final class NetworkHelper {
    private final OkHttpClient client = new OkHttpClient();
    public OkHttpClient getClient() { return client; }
}
