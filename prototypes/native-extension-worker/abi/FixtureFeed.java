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
    private static Request request;

    static void prepare(InputStream stream, int operation, int page, String query) {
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
        request = value;
        continuation = call;
        return operation == 1 ? receive() : IntrinsicsKt.getCOROUTINE_SUSPENDED();
    }

    static void resume() {
        if (pending == null || mode == 1) throw new SecurityException();
        continuation.resumeWith(receive());
    }

    private static MangasPage receive() {
        try (okhttp3.Response response = exchange(request)) {
            return pending.onReply(mode, response);
        }
    }

    public static okhttp3.Response exchange(Request value) {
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
