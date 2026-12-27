package fixture;

import eu.kanade.tachiyomi.source.Source;
import eu.kanade.tachiyomi.source.model.*;
import kotlin.coroutines.*;

public final class SourceCheck implements Continuation<MangasPage> {
    static final class AppRef extends uy.kohesive.injekt.api.FullTypeReference<android.app.Application> {
        AppRef() { }
    }

    public CoroutineContext getContext() { return EmptyCoroutineContext.INSTANCE; }
    private boolean awaiting;
    private MangasPage completed;

    public void resumeWith(Object value) {
        if (!awaiting || completed != null) throw new SecurityException();
        kotlin.ResultKt.throwOnFailure(value);
        completed = (MangasPage)value;
    }

    public static String check(Object instance, java.io.InputStream input, long id, int mode, int page, String query) throws java.io.IOException {
        uy.kohesive.injekt.api.InjektFactory services = uy.kohesive.injekt.InjektKt.getInjekt();
        android.content.Context context = services.getInstance(new AppRef().getType());
        kotlinx.serialization.json.Json json = services.getInstance(kotlinx.serialization.json.Json.class);
        kotlinx.serialization.protobuf.ProtoBuf proto = services.getInstance(kotlinx.serialization.protobuf.ProtoBuf.class);
        if (!"42".equals(json.parseToJsonElement("42").toString()) || proto.getSerializersModule() == null)
            throw new AssertionError("Serialization unavailable");
        if (context != services.getInstance(android.content.Context.class)) throw new AssertionError();
        try {
            services.getInstance(java.io.File.class);
            throw new AssertionError("Unregistered service accessible");
        } catch (SecurityException expected) { }
        try {
            java.lang.reflect.Method exercise = instance.getClass().getMethod("exercisePreferences",
                    android.content.Context.class, String.class);
            exercise.invoke(instance,context,"first");
            exercise.invoke(instance,context,"second");
            exercise.invoke(instance,new android.content.Context(),"first");
        } catch (ReflectiveOperationException failure) { throw new SecurityException(failure); }
        try {
            context.getSharedPreferences("first",1);
            throw new AssertionError("Non-private preferences allowed");
        } catch (SecurityException expected) { }
        try {
            context.getSharedPreferences("first",0).edit().putString("k",new String(new char[2049]));
            throw new AssertionError("Unbounded preferences allowed");
        } catch (IllegalArgumentException expected) { }
        Source source = null;
        for (Source candidate : ((eu.kanade.tachiyomi.source.SourceFactory)instance).createSources()) {
            if (candidate.getId() != id) continue;
            if (source != null) throw new SecurityException();
            source = candidate;
        }
        if (source == null || !"Synthetic".equals(source.getName()) ||
                !"en".equals(((eu.kanade.tachiyomi.source.CatalogueSource)source).getLang()) || !source.getSupportsLatest()) throw new SecurityException();
        SourceCheck call = new SourceCheck();
        FixtureFeed.prepare(input, mode, page, query);
        Object returned;
        switch (mode) {
            case 1: returned = source.getPopularManga(page, call); break;
            case 2: returned = source.getLatestUpdates(page, call); break;
            case 3: returned = source.getSearchManga(page, query, source.getFilterList(), call); break;
            default: throw new SecurityException();
        }
        boolean suspended = returned == kotlin.coroutines.intrinsics.IntrinsicsKt.getCOROUTINE_SUSPENDED();
        if (suspended != (mode != 1)) throw new SecurityException();
        call.awaiting = suspended;
        if (suspended) FixtureFeed.resume();
        String title = FixtureFeed.title();
        call.awaiting = false;
        MangasPage result = suspended ? call.completed : (MangasPage)returned;
        if (result == null || result.getHasNextPage() || result.getMangas().size() > 1) throw new SecurityException();
        if (result.getMangas().isEmpty()) return source.getId() + "|empty";
        SManga item = result.getMangas().get(0);
        if (!title.equals(item.getTitle()) || !"/series/a".equals(item.getUrl())) throw new SecurityException();
        if (!"Generated author".equals(item.getAuthor()) || !"Generated artist".equals(item.getArtist()) ||
                !("Generated description: " + title).equals(item.getDescription()) ||
                !("/art/" + title + ".png").equals(item.getThumbnail_url()) ||
                item.getStatus() != 1 || !"Test".equals(item.getGenre()) || !item.getInitialized())
            throw new SecurityException();
        return source.getId() + "|" + item.getUrl() + "|" + item.getTitle();
    }
}
