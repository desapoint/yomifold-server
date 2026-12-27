package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;

public final class SourceCheck implements Continuation<MangasPage> {
    public CoroutineContext getContext() { return EmptyCoroutineContext.INSTANCE; }
    private boolean awaiting;
    private MangasPage completed;

    public void resumeWith(Object value) {
        if (!awaiting || completed != null) throw new SecurityException();
        kotlin.ResultKt.throwOnFailure(value);
        completed = (MangasPage)value;
    }

    public static String check(Object instance, java.io.InputStream input, long id, int mode, int page, String query) throws java.io.IOException {
        Source source = null;
        for (Source candidate : ((eu.kanade.tachiyomi.source.SourceFactory)instance).createSources()) {
            if (candidate.getId() != id) continue;
            if (source != null) throw new SecurityException();
            source = candidate;
        }
        if (source == null || !"Synthetic".equals(source.getName()) ||
                !"en".equals(source.getLanguage()) || !source.getSupportsLatest()) throw new SecurityException();
        SourceCheck call = new SourceCheck();
        Object returned;
        switch (mode) {
            case 1: returned = source.getPopularManga(page, call); break;
            case 2: returned = source.getLatestUpdates(page, call); break;
            case 3: returned = source.getSearchManga(page, query, source.getFilterList(), call); break;
            default: throw new SecurityException();
        }
        boolean suspended = returned == kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED();
        if (suspended != (mode != 1)) throw new SecurityException();
        System.out.write(1);
        System.out.write(0);
        System.out.flush();
        byte[] reply = new byte[32];
        try {
            new java.io.DataInputStream(input).readFully(reply);
        } catch (java.io.EOFException truncated) {
            throw new SecurityException("Unexpected fixture response", truncated);
        }
        String title = new String(reply, java.nio.charset.StandardCharsets.US_ASCII);
        if (input.read() != -1 || !title.matches("[0-9a-f]{32}"))
            throw new SecurityException("Unexpected fixture response");
        call.awaiting = suspended;
        FixtureFeed.deliver(title, suspended);
        call.awaiting = false;
        MangasPage result = suspended ? call.completed : (MangasPage)returned;
        if (result == null || result.getHasNextPage() || result.getMangas().size() > 1) throw new SecurityException();
        if (result.getMangas().isEmpty()) return source.getId() + "|empty";
        SManga item = result.getMangas().get(0);
        if (!title.equals(item.getTitle()) || !"/series/a".equals(item.getUrl())) throw new SecurityException();
        return source.getId() + "|" + item.getUrl() + "|" + item.getTitle();
    }
}
