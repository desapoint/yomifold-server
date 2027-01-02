import com.googlecode.d2j.dex.Dex2jar;
import com.googlecode.d2j.dex.DexExceptionHandler;
import java.io.*;
import com.googlecode.d2j.Method;
import com.googlecode.d2j.node.*;
import com.googlecode.d2j.node.insn.*;
import com.googlecode.d2j.reader.*;
import com.googlecode.d2j.visitors.DexFileVisitor;
import java.util.*;
import java.nio.charset.StandardCharsets;

public final class StockConversion extends ByteArrayOutputStream implements DexExceptionHandler {
    @Override public void handleFileException(Exception e) {
        throw new IllegalArgumentException("Stock conversion failed", e);
    }

    @Override public void handleMethodTranslateException(com.googlecode.d2j.Method method,
            com.googlecode.d2j.node.DexMethodNode node, org.objectweb.asm.MethodVisitor visitor, Exception e) {
        throw new IllegalArgumentException("Stock method conversion failed", e);
    }


    private final int limit;
    private StockConversion(int limit) { this.limit = limit; }

    private void checkSpace(int len) {
        if (len < 0 || len > limit - size()) throw new IllegalArgumentException("Conversion budget");
    }

    @Override public void write(int value) {
        checkSpace(1);
        super.write(value);
    }

    @Override public void write(byte[] bytes, int offset, int len) {
        checkSpace(len);
        super.write(bytes, offset, len);
    }

    // Evidence is supplied only by the compiled host loader. An APK cannot select a budget.
    // Hash sorted, slash-separated JVM names, LF between entries and no trailing LF.
    private static String digest(byte[] input) throws Exception {
        return HexFormat.of().formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(input));
    }

    public static Map<String, byte[]> profile(byte[] dex, String expectedDex, int count,
                                               String inventoryHash) throws Exception {
        int limit;
        if (count >= 1 && count <= 32 && dex.length >= 1 && dex.length <= 65536)
            limit = 128 * 1024;
        else if (count == 89 && (dex.length == 94372 || dex.length == 94664) &&
                inventoryHash.equals("783a0a0c920acf536c39f4489fdc45ec797f4ad69676e9a6cd6c6e53f517e0d5"))
            limit = 192 * 1024;
        else if (count == 186 && dex.length == 164560 &&
                inventoryHash.equals("1f62ea5ebe6094d625a2c95bf081dea04d43dcb76daa82089af3867f9ffcd362"))
            limit = 384 * 1024;
        else throw new SecurityException("Unqualified conversion budget");
        if (!digest(dex).equals(expectedDex)) throw new SecurityException("Unreviewed DEX");

        var reader = MultiDexFileReader.open(dex);
        return translate(reader, verifyInventory(reader.getClassNames(), count, inventoryHash), limit);
    }

    static Set<String> verifyInventory(List<String> descriptors, int count, String inventoryHash) throws Exception {
        var names = new TreeSet<String>();
        if (descriptors.size() != count) throw new SecurityException("Class count changed");
        for (String descriptor : descriptors) {
            if (descriptor.length() < 3 || descriptor.length() > 258 ||
                    !descriptor.startsWith("L") || !descriptor.endsWith(";")) throw new SecurityException();
            String name = descriptor.substring(1, descriptor.length() - 1);
            for (int i = 0; i < name.length(); i++) {
                char c = name.charAt(i);
                if (c < 33 || c > 126 || c == '.' || c == ';' || c == '[') throw new SecurityException();
            }
            if (name.startsWith("/") || name.endsWith("/") || name.contains("//")) throw new SecurityException();
            if (!names.add(name)) throw new SecurityException("Duplicate class");
        }
        if (!digest(String.join("\n", names).getBytes(StandardCharsets.US_ASCII)).equals(inventoryHash))
            throw new SecurityException("Class inventory changed");
        return new HashSet<>(names);
    }

    private static Map<String, byte[]> translate(BaseDexFileReader reader, Set<String> approved, int limit) throws Exception {
        var sink = new StockConversion(limit);
        try {
            sink.write(new byte[limit + 1], 0, limit + 1);
            throw new AssertionError("Missing conversion bound");
        } catch (IllegalArgumentException denied) { }
        Dex2jar.from(new Constructors(reader)).withExceptionHandler(sink)
            .dontSanitizeNames(true).skipDebug(true).computeFrames(true).doTranslate(sink);
        if (sink.size() == 0) throw new IOException();
        var in = new DataInputStream(new ByteArrayInputStream(sink.toByteArray()));
        var result = new HashMap<String, byte[]>();
        while (in.available() > 0) {
            int length = in.readInt();
            if (length < 1 || length > 256) throw new IOException();
            String name = new String(in.readNBytes(length), StandardCharsets.US_ASCII);
            if (!approved.remove(name)) throw new SecurityException("Unexpected class");
            int size = in.readInt();
            if (size < 1 || size > in.available()) throw new IOException();
            result.put(name.replace('/', '.'), in.readNBytes(size));
        }
        if (!approved.isEmpty()) throw new SecurityException("Missing classes");
        return result;
    }

    // D8/R8 can inline an empty constructor into the allocation site.
    // A JVM must initialize the exact allocated type, even for this trivial case.
    static final class Constructors implements BaseDexFileReader {
        private final BaseDexFileReader input;
        Constructors(BaseDexFileReader input) { this.input = input; }
        public int getDexVersion() { return input.getDexVersion(); }
        public List<String> getClassNames() { return input.getClassNames(); }
        public void accept(DexFileVisitor visitor) { accept(visitor, 0); }
        public void accept(DexFileVisitor visitor, int flags, int index) { throw new UnsupportedOperationException(); }
        public void accept(DexFileVisitor visitor, int flags) {
            DexFileNode file = new DexFileNode();
            input.accept(file, flags);
            Map<String, DexClassNode> eligible = new HashMap<>();
            for (var type : file.clzs) {
                if ((type.access & 0x600) != 0) continue;
                if (type.methods == null || type.methods.stream().noneMatch(m -> "<init>".equals(m.method.getName())))
                    eligible.put(type.className, type);
            }
            Map<String, Method> used = new TreeMap<>();
            for (var type : file.clzs) if (type.methods != null) for (var method : type.methods) {
                if (method.codeNode == null) continue;
                var body = method.codeNode.stmts;
                // R8 serializer singleton with an inlined one-reference superconstructor.
                if (eligible.containsKey(type.className) && method.method.getName().equals("<clinit>") &&
                    body.size() == 7 && body.get(0) instanceof TypeStmtNode make && make.op == Op.NEW_INSTANCE &&
                    make.type.equals(type.className) && body.get(1) instanceof FieldStmtNode load &&
                    load.op == Op.SGET_OBJECT && load.a != make.a && body.get(2) instanceof MethodStmtNode serializer &&
                    (serializer.op == Op.INVOKE_VIRTUAL || serializer.op == Op.INVOKE_STATIC) &&
                    serializer.method.getName().equals("serializer") && serializer.args.length == 1 &&
                    serializer.args[0] == load.a && serializer.method.getDesc().endsWith(")Lkotlinx/serialization/KSerializer;") &&
                    body.get(3) instanceof Stmt1RNode move && move.op == Op.MOVE_RESULT_OBJECT && move.a == load.a &&
                    body.get(4) instanceof MethodStmtNode init && init.op == Op.INVOKE_DIRECT &&
                    init.method.getName().equals("<init>") && init.method.getOwner().equals(type.superClass) &&
                    init.method.getDesc().equals("(Lkotlinx/serialization/KSerializer;)V") &&
                    Arrays.equals(init.args, new int[] { make.a, move.a }) &&
                    body.get(5) instanceof FieldStmtNode put && put.op == Op.SPUT_OBJECT && put.a == make.a &&
                    put.field.getOwner().equals(make.type) && put.field.getType().equals(make.type) &&
                    body.get(6).op == Op.RETURN_VOID) {
                    if (used.put(make.type, init.method) != null) throw new SecurityException();
                    body.set(4,new MethodStmtNode(init.op, init.args, new Method(make.type, "<init>", init.method.getProto())));
                }
                for (int i = 1; i < body.size(); i++) {
                    int start = i - 1;
                    while (start > 0 && i - start <= 2 && body.get(start) instanceof ConstStmtNode) start--;
                    if (!(body.get(start) instanceof TypeStmtNode allocation) || allocation.op != Op.NEW_INSTANCE ||
                            !eligible.containsKey(allocation.type) || !(body.get(i) instanceof MethodStmtNode call) ||
                            call.op != Op.INVOKE_DIRECT || call.args.length == 0 || call.args[0] != allocation.a ||
                            !call.method.getOwner().equals(eligible.get(allocation.type).superClass) ||
                            !"<init>".equals(call.method.getName())) continue;
                    boolean trivial = call.method.getOwner().equals("Ljava/lang/Object;") && call.method.getDesc().equals("()V");
                    boolean coroutine = call.method.getOwner().equals("Lkotlin/coroutines/jvm/internal/ContinuationImpl;") &&
                            call.method.getDesc().equals("(Lkotlin/coroutines/Continuation;)V");
                    boolean enumeration = call.method.getOwner().equals("Ljava/lang/Enum;") &&
                            call.method.getDesc().equals("(Ljava/lang/String;I)V") && type.className.equals(allocation.type) &&
                            (type.access & 0x4000) != 0 && method.method.getName().equals("<clinit>");
                    if (!enumeration && (!trivial && !coroutine || start != i-1)) continue;
                    if (call.args.length != 1 + call.method.getParameterTypes().length) throw new SecurityException();
                    body.set(i, new MethodStmtNode(call.op, call.args, new Method(allocation.type, "<init>", call.method.getProto())));
                    used.put(allocation.type, call.method);
                }
            }
            Set<String> internal = new HashSet<>();
            for (var type : file.clzs) internal.add(type.className);
            // Preserve the declared virtual receiver type across joins where the
            // converter conservatively merges distinct implementations to Object.
            for (var type : file.clzs) if (type.methods != null) for (var method : type.methods) {
                if (method.codeNode == null) continue;
                var body = method.codeNode.stmts;
                if (method.method.getName().startsWith("<") ||
                        body.stream().noneMatch(insn -> insn instanceof com.googlecode.d2j.node.insn.JumpStmtNode)) continue;
                for (int i = body.size() - 1; i >= 0; i--) {
                    if (body.get(i) instanceof MethodStmtNode call && call.op == Op.INVOKE_VIRTUAL &&
                            internal.contains(call.method.getOwner())) {
                        body.add(i, new TypeStmtNode(Op.CHECK_CAST, call.args[0], -1, call.method.getOwner()));
                    } else if (body.get(i) instanceof FieldStmtNode field && field.op.name().startsWith("IGET") &&
                            internal.contains(field.field.getOwner())) {
                        body.add(i, new TypeStmtNode(Op.CHECK_CAST, field.b, -1, field.field.getOwner()));
                    }
                }
            }
            for (String name : used.keySet()) {
                Method parent = used.get(name);
                int[] args = java.util.stream.IntStream.rangeClosed(0, parent.getParameterTypes().length).toArray();
                var constructor = eligible.get(name).visitMethod(parent.getOwner().equals("Ljava/lang/Enum;") ? 0x10002 : 0x10001, new Method(name, "<init>", parent.getProto()));
                var code = constructor.visitCode();
                code.visitRegister(args.length);
                code.visitMethodStmt(Op.INVOKE_DIRECT, args, parent);
                code.visitStmt0R(Op.RETURN_VOID);
                code.visitEnd();
                constructor.visitEnd();
            }
            file.accept(visitor);
        }
    }
}
