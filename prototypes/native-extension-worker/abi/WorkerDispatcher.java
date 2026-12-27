package fixture;

import java.util.ArrayDeque;
import kotlin.coroutines.CoroutineContext;
import kotlinx.coroutines.CoroutineDispatcher;

// No thread creation or default global executor. Dispatch stays on the invoking worker.
final class WorkerDispatcher extends CoroutineDispatcher {
    private final Thread owner = Thread.currentThread();
    private final ArrayDeque<Runnable> tasks = new ArrayDeque<>();
    private int remaining = 64;
    WorkerDispatcher() { }
    public void dispatch(CoroutineContext context, Runnable task) {
        if (Thread.currentThread() != owner || remaining-- <= 0 || tasks.size() >= 8)
            throw new SecurityException("Dispatcher budget");
        tasks.addLast(task);
    }
    void drain() {
        while (!tasks.isEmpty()) tasks.removeFirst().run();
    }
}
