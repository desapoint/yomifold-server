package fixture;

import eu.kanade.tachiyomi.source.model.MangasPage;
import kotlin.coroutines.Continuation;
import kotlin.coroutines.intrinsics.IntrinsicsKt;
import okhttp3.*;
import java.io.*;

public final class FixtureFeed {
    public interface Response { MangasPage onReply(int mode, okhttp3.Response response); }
    private static Response pending;
    private static Continuation<? super MangasPage> continuation;
    private static String title;
    private static InputStream input;
    private static int mode;
    private static HttpUrl expected;


    static void prepare(InputStream stream, int operation, int page, String query) throws IOException {
        if (input != null) throw new SecurityException();
        input = stream;
        mode = operation;
        String path = operation == 1 ? "popular" : operation == 2 ? "latest" : "search";
        HttpUrl.Builder url = new HttpUrl.Builder().scheme("https").host("fixture.invalid")
                .addPathSegment(path).addQueryParameter("page", Integer.toString(page));
        if (operation == 3) url.addQueryParameter("q", query);
        expected = url.build();
        // Exercise policy before emitting any slot marker, including on the immediate path.
        reject(new Request.Builder().url("https://other.invalid/").build());
        reject(new Request.Builder().url(expected.newBuilder().addQueryParameter("extra", "1").build()).build());
        reject(new Request.Builder().url(expected).header("Cookie", "denied").build());
        reject(new Request.Builder().url(expected).head().build());
        Call deferred = new OkHttpClient().newCall(new Request.Builder().url(expected).build());
        CancelCheck check = new CancelCheck();
        deferred.enqueue(check);
        if (check.done) throw new AssertionError("Inline callback");
        try {
            new OkHttpClient().newCall(deferred.request()).enqueue(check);
            throw new AssertionError("Second outstanding call accepted");
        } catch (IllegalStateException denied) { }
        deferred.cancel();
        OkHttpClient.dispatch();
        if (!check.done) throw new AssertionError("Cancellation was not delivered");
        try {
            OkHttpClient.dispatch();
            throw new AssertionError("Repeated callback");
        } catch (IllegalStateException denied) { }
        okhttp3.Call cancelled = new okhttp3.OkHttpClient().newCall(new Request.Builder().url(expected).build());
        cancelled.cancel();
        try {
            cancelled.execute();
            throw new AssertionError("Cancelled request accepted");
        } catch (IOException denied) {
            if (!cancelled.isCanceled()) throw new AssertionError();
        }
        try {
            cancelled.execute();
            throw new AssertionError("Replayed request accepted");
        } catch (IllegalStateException denied) {
            // Each call can be consumed only once.
        } catch (IOException unexpected) {
            throw new AssertionError(unexpected);
        }
    }

    private static boolean permitted(Request value) {
        return expected.equals(value.url()) && value.method().equals("GET")
                && value.body() == null && value.headers().size() == 0;
    }

    private static void reject(Request value) {
        okhttp3.Call call = new okhttp3.OkHttpClient().newCall(value);
        try {
            call.execute();
            throw new AssertionError("Unexpected HTTP request accepted");
        } catch (SecurityException expectedDenial) {
            if (!call.isExecuted()) throw new AssertionError();
        } catch (IOException unexpected) {
            throw new AssertionError(unexpected);
        }
    }

    static String title() {
        if (title == null) throw new SecurityException();
        return title;
    }

    public static Object start(Response handler, Request value, Continuation<? super MangasPage> call, int operation) {
        if (pending != null || handler == null || call == null || operation != mode || !permitted(value))
            throw new SecurityException();
        pending = handler;
        continuation = call;
        if (mode == 1) {
            try (okhttp3.Response response = exchange(value)) {
                return handler.onReply(mode, response);
            }
        }
        uy.kohesive.injekt.InjektKt.getInjekt()
                .<eu.kanade.tachiyomi.network.NetworkHelper>getInstance(
                        eu.kanade.tachiyomi.network.NetworkHelper.class)
                .getClient().newCall(value).enqueue(new Reply());
        return IntrinsicsKt.getCOROUTINE_SUSPENDED();
    }

    static final class CancelCheck implements Callback {
        boolean done;
        CancelCheck() { }
        public void onFailure(Call call, IOException error) {
            if (done || !call.isCanceled()) throw new AssertionError();
            done = true;
        }
        public void onResponse(Call call, okhttp3.Response response) { throw new AssertionError(); }
    }

    static final class Reply implements Callback {
        Reply() { }
        public void onFailure(Call call, IOException error) {
            throw new SecurityException("Broker call failed", error);
        }
        public void onResponse(Call call, okhttp3.Response response) {
            continuation.resumeWith(pending.onReply(mode, response));
        }
    }

    static void resume() throws IOException {
        if (pending == null || mode == 1) throw new SecurityException();
        OkHttpClient.dispatch();
    }

    // A development transcript can only access numbered slots, never an arbitrary host URL.
    // Installed only by the separate offline factory runner. No network implementation.
    static java.util.function.BiPredicate<Integer, Request> transcript;
    static java.util.Map<String, String> preferences = java.util.Collections.emptyMap();
    public static String preference(String key) { return preferences.get(key); }
    public static boolean offlineFactory() { return transcript != null; }
    private static String[] plan;
    private static int offset;
    public static int preferenceLimit() { return plan == null ? 2048 : 12288; }
    private static int remaining = 212992;
    // Only the single-request factory preview can reserve a second reply frame.
    static boolean paired;
    private static byte[] joined(DataInputStream data, int first) throws IOException {
        if (transcript == null || plan.length != 1 || offset != 1 || first != 8192)
            throw new SecurityException("Unexpected page frame");
        byte[] digest = new byte[32];
        data.readFully(digest);
        byte[] head = new byte[first - digest.length];
        data.readFully(head);
        int second = data.readInt();
        if (second < 33 || second > 8192 || second > remaining)
            throw new SecurityException("Invalid continuation size");
        remaining -= second;
        byte[] page = java.util.Arrays.copyOf(head, head.length + second);
        data.readFully(page, head.length, second);
        if (data.read() != -1) throw new SecurityException("Trailing page data");
        try {
            if (!java.security.MessageDigest.isEqual(digest, java.security.MessageDigest.getInstance("SHA-256").digest(page)))
                throw new SecurityException("Page digest mismatch");
        } catch (java.security.NoSuchAlgorithmException error) {
            throw new SecurityException(error);
        }
        return page;
    }

    static void script(InputStream stream, String... urls) {
        if (input != null || urls.length > 8) throw new SecurityException();
        input = stream;
        plan = urls.clone();
    }
    public static okhttp3.Response exchange(Request value) {
        if (plan != null) {
            if (offset >= plan.length || !value.method().equals("GET") || value.body() != null ||
                    !value.url().isHttps() || (transcript == null ? !plan[offset].equals(value.url().toString()) : !transcript.test(offset, value)))
                throw new SecurityException("Unapproved request");
            System.out.write(++offset);
            System.out.flush();
            try {
                DataInputStream data = new DataInputStream(input);
                int size = data.readInt();
                int limit = transcript != null ? 8192 : offset == 8 ? 65536 : offset == 7 ? 81920 : offset == 2 ? 49152 : offset == 3 ? 163840 : offset == 4 ? 24576 : 128;
                if (size < 1 || size > limit || (offset < 7 && size > remaining)) throw new SecurityException("Invalid reply size");
                if (offset < 7) remaining -= size;
                byte[] bytes;
                if (paired) bytes = joined(data, size);
                else {
                    bytes = new byte[size];
                    data.readFully(bytes);
                }
                return new okhttp3.Response.Builder().request(value).protocol(Protocol.HTTP_1_1)
                        .code(200).message("OK").body(ResponseBody.create(bytes, null)).build();
            } catch (IOException failure) {
                throw new SecurityException("Incomplete reply", failure);
            }
        }
        if (expected == null || !permitted(value)) throw new SecurityException();
        if (title != null) throw new SecurityException();
        System.out.write(1);
        System.out.write(0);
        System.out.flush();
        byte[] reply = new byte[32];
        try {
            new DataInputStream(input).readFully(reply);
            if (input.read() != -1) throw new SecurityException("Unexpected fixture response");
        } catch (IOException truncated) {
            throw new SecurityException("Unexpected fixture response", truncated);
        }
        title = new String(reply, java.nio.charset.StandardCharsets.US_ASCII);
        if (!title.matches("[0-9a-f]{32}")) throw new SecurityException("Unexpected fixture response");
        return new okhttp3.Response.Builder().request(value)
                .protocol(Protocol.HTTP_1_1).code(200).message("OK")
                .body(ResponseBody.create(reply, null)).build();
    }
}
