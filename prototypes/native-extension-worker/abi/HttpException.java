package eu.kanade.tachiyomi.network;

public final class HttpException extends java.io.IOException {
    private final int code;
    public HttpException(int code) { super("HTTP " + code); this.code = code; }
    public int getCode() { return code; }
}
