package fixture;

import eu.kanade.tachiyomi.source.model.MangasPage;
import kotlin.coroutines.Continuation;
import kotlin.coroutines.intrinsics.IntrinsicsKt;

// One operation per process. Dispatch on the confined thread after the source returns.
public final class FixtureFeed {
    public interface Response { MangasPage onReply(); }
    private static Response pending;
    private static Continuation<? super MangasPage> continuation;
    private static String title;

    public static String read() {
        if (title == null) throw new SecurityException();
        return title;
    }

    public static Object defer(Response response, Continuation<? super MangasPage> call) {
        if (title != null || pending != null || response == null || call == null) throw new SecurityException();
        pending = response;
        continuation = call;
        return IntrinsicsKt.getCOROUTINE_SUSPENDED();
    }

    static void deliver(String value, boolean suspended) {
        if (title != null || suspended != (pending != null)) throw new SecurityException();
        title = value;
        if (suspended) continuation.resumeWith(pending.onReply());
    }
}
