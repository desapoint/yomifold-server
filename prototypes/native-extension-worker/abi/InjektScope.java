package uy.kohesive.injekt.api;

import android.app.Application;
import eu.kanade.tachiyomi.network.NetworkHelper;
import java.lang.reflect.Type;

// One scope per isolated worker invocation. No registrar or reflection-based construction.
public final class InjektScope implements InjektFactory {
    private final Application app = new Application();
    private final NetworkHelper network = new NetworkHelper();

    @SuppressWarnings("unchecked")
    public <T> T getInstance(Type type) {
        if (type == Application.class || type == android.content.Context.class) return (T)app;
        if (type == NetworkHelper.class) return (T)network;
        if (type == kotlinx.serialization.json.Json.class) return (T)kotlinx.serialization.json.JsonKt.Json(
                kotlinx.serialization.json.Json.Default, builder -> {
                    builder.setIgnoreUnknownKeys(true);
                    return kotlin.Unit.INSTANCE;
                });
        if (type == kotlinx.serialization.protobuf.ProtoBuf.class) return (T)kotlinx.serialization.protobuf.ProtoBuf.Default;
        throw new SecurityException("Unsupported worker service");
    }
}
