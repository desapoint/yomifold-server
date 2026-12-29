import java.io.DataInputStream;

// No offline arguments and no operation or class selected by the APK.
public final class FactorySearch extends FactoryLoader {
    public static void main(String[] args) throws Exception {
        if (args.length != 2 || !"search".equals(args[0]) ||
                !("2499283573021220255".equals(args[1]) || "4505830566611664829".equals(args[1])))
            throw new IllegalArgumentException("Unsupported factory request");
        new FactorySearch().run(Long.parseLong(args[1]), "BrokerSearch", "search");
    }

    @Override void prepare(Class<?> check, DataInputStream frame, String language, long requested) throws Exception {
        check.getMethod("bind", long.class, DataInputStream.class, String.class).invoke(null, requested, frame, language);
    }
}
