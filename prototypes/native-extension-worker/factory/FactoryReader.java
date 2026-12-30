import java.io.DataInputStream;

public final class FactoryReader extends FactoryLoader {
    public static void main(String[] args) throws Exception {
        if (args.length != 2 || !"read".equals(args[0]) ||
                !("2499283573021220255".equals(args[1]) || "4505830566611664829".equals(args[1])))
            throw new IllegalArgumentException("Unsupported reader request");
        new FactoryReader().run(Long.parseLong(args[1]), "BrokerReader", "read");
    }

    @Override void prepare(Class<?> check, DataInputStream frame, String language, long requested) throws Exception {
        check.getMethod("bind", DataInputStream.class, String.class, long.class).invoke(null, frame, language, requested);
    }
}
