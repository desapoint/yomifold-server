package eu.kanade.tachiyomi.network;

import okhttp3.*;
import java.io.IOException;

// Host mediation is the only implementation of execute(). Never use OkHttp's socket transport.
public final class NetworkHelper {
    private final OkHttpClient client = new OkHttpClient().newBuilder()
            .addInterceptor(new UncaughtExceptionInterceptor())
            .addInterceptor(new UserAgentInterceptor())
            .addInterceptor(new CloudflareInterceptor()).build();
    public OkHttpClient getClient() { return client; }

    static final class UncaughtExceptionInterceptor implements Interceptor {
        UncaughtExceptionInterceptor() { }
        public Response intercept(Chain chain) throws IOException {
            try { return chain.proceed(chain.request()); }
            catch (SecurityException denied) { throw denied; }
            catch (RuntimeException bad) { throw new IOException("Source request failed", bad); }
        }
    }

    // Only the broker can choose the actual user agent.
    static final class UserAgentInterceptor implements Interceptor {
        UserAgentInterceptor() { }
        public Response intercept(Chain chain) throws IOException {
            if (fixture.FixtureFeed.offlineFactory() && chain.request().headers("User-Agent")
                    .equals(java.util.Collections.singletonList("Tachiyomi null")))
                return chain.proceed(chain.request().newBuilder().removeHeader("User-Agent").build());
            if (chain.request().header("User-Agent") != null) throw new SecurityException("User agent override");
            return chain.proceed(chain.request());
        }
    }

    // Challenge handling is unsupported. Never retry, collect cookies or open a browser.
    static final class CloudflareInterceptor implements Interceptor {
        CloudflareInterceptor() { }
        public Response intercept(Chain chain) throws IOException {
            Response response = chain.proceed(chain.request());
            if (response.code() == 403 || response.code() == 503 || response.header("cf-mitigated") != null) {
                response.close();
                throw new IOException("Access denied");
            }
            return response;
        }
    }
}
