package uy.kohesive.injekt;

import uy.kohesive.injekt.api.InjektScope;

public final class InjektKt {
    private static final InjektScope scope = new InjektScope();
    public static InjektScope getInjekt() { return scope; }
}
