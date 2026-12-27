package uy.kohesive.injekt.api;

public interface InjektFactory {
    <T> T getInstance(java.lang.reflect.Type type);
}
