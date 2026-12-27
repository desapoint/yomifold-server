package uy.kohesive.injekt.api;

import java.lang.reflect.*;

public abstract class FullTypeReference<T> {
    protected FullTypeReference() { }
    public final Type getType() {
        Type parent = getClass().getGenericSuperclass();
        if (!(parent instanceof ParameterizedType)) throw new SecurityException();
        ParameterizedType ref = (ParameterizedType)parent;
        if (ref.getRawType() != FullTypeReference.class) throw new SecurityException();
        return ref.getActualTypeArguments()[0];
    }
}
