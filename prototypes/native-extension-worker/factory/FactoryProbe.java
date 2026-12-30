import java.io.*;
import java.util.*;

// Standalone qualification only. The production FactorySearch cannot dispatch reader operations.
public final class FactoryProbe extends FactoryLoader {
    private boolean preview, single, live;
    private String[] args;

    public static void main(String[] args) throws Exception {
        new FactoryProbe().start(args);
    }

    private void start(String[] args) throws Exception {
        if (args.length == 2 && args[0].equals("reader") &&
                ("2499283573021220255".equals(args[1]) || "4505830566611664829".equals(args[1]))) {
            this.args = args;
            run(Long.parseLong(args[1]), "FactoryCheck", "reader");
            return;
        }
        preview = args.length > 0 && args[0].equals("preview");
        if (preview) args = Arrays.copyOfRange(args, 1, args.length);
        live = !preview && Arrays.equals(args, new String[]{"approved-search"});
        single = args.length == 4 && args[0].equals("operation");
        if (!live && !single && args.length != 0) throw new IllegalArgumentException();
        if (preview && (!single || !"popular".equals(args[2]) && !"latest".equals(args[2])))
            throw new IllegalArgumentException();
        this.args = args;
        run(single ? Long.parseLong(args[1]) : 2499283573021220255L, "FactoryCheck", live ? "approvedSearch" : "offline");
    }

    @Override void prepare(Class<?> check, DataInputStream frame, String language, long requested) throws Exception {
        if (args.length == 2 && args[0].equals("reader")) {
            check.getMethod("bindReader", InputStream.class, String.class).invoke(null, frame, language);
            return;
        }
        check.getMethod("start", InputStream.class, boolean.class, String.class, String.class, String.class)
                .invoke(null, frame, live, language, single ? args[2] : "", single ? args[3] : "");
        if (preview) check.getField("preview").setBoolean(null, true);
    }
}
