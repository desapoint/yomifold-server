package android.os;
public final class SystemClock {
    private SystemClock() {}
    public static long elapsedRealtime() { return java.util.concurrent.TimeUnit.NANOSECONDS.toMillis(System.nanoTime()); }
}
