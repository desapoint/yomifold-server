const visibleInterval = 5_000;
const visibleRetry = 2_000;
const hiddenInterval = 30_000;
const hiddenRetry = 10_000;

export const appearanceChanges = typeof window !== 'undefined' && typeof BroadcastChannel !== 'undefined'
  ? new BroadcastChannel('yomifold-appearance') : undefined;

export function monitorConnection(
  probe: (signal: AbortSignal, reconnecting: boolean) => Promise<boolean>,
  onStatus: (reachable: boolean) => void,
) {
  let timer: number | undefined;
  let pending: AbortController | undefined;
  let reachable: boolean | undefined;

  function schedule() {
    window.clearTimeout(timer);
    const hidden = document.visibilityState === 'hidden';
    const interval = reachable === false
      ? (hidden ? hiddenRetry : visibleRetry)
      : (hidden ? hiddenInterval : visibleInterval);
    timer = window.setTimeout(check, interval);
  }

  async function check() {
    window.clearTimeout(timer);
    pending?.abort();
    const request = new AbortController();
    pending = request;
    const signal = AbortSignal.any([request.signal, AbortSignal.timeout(5_000)]);
    const next = await probe(signal, reachable === false).catch(() => false);
    if (request.signal.aborted) return;
    pending = undefined;
    reachable = next;
    onStatus(next);
    schedule();
  }

  function onVisibilityChange() {
    if (document.visibilityState === 'visible') void check();
    else if (!pending) schedule();
  }

  void check();
  window.addEventListener('offline', check);
  window.addEventListener('online', check);
  document.addEventListener('visibilitychange', onVisibilityChange);
  appearanceChanges?.addEventListener('message', check);
  return () => {
    pending?.abort();
    window.clearTimeout(timer);
    window.removeEventListener('offline', check);
    window.removeEventListener('online', check);
    document.removeEventListener('visibilitychange', onVisibilityChange);
    appearanceChanges?.removeEventListener('message', check);
  };
}
