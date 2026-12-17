import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { csrfFetch } from './api';
import { appearanceChanges } from './connectionMonitor';
import { useToast } from './Toast';

export type Appearance = { theme: 'yomi' | 'ink' | 'paper'; accent: 'default' | 'mint' | 'coral' };

const defaults: Appearance = { theme: 'yomi', accent: 'default' };
const url = '/api/appearance';

export function useAppearance(signedIn: boolean, refresh: { revision: string | null }, onSignedOut: () => void) {
  const [appearance, setAppearance] = useState(defaults);
  const [saving, setSaving] = useState(false);
  const pending = useRef(false);
  const saveRevision = useRef(0);
  const lastRefresh = useRef<typeof refresh>(undefined);
  const notify = useToast();

  const visibleAppearance = signedIn ? appearance : defaults;
  useLayoutEffect(() => {
    document.documentElement.dataset.theme = visibleAppearance.theme;
    document.documentElement.dataset.accent = visibleAppearance.accent;
  }, [visibleAppearance]);

  useEffect(() => {
    if (!signedIn) {
      lastRefresh.current = undefined;
      return;
    }
    if (saving || lastRefresh.current === refresh) return;
    const request = new AbortController();
    let timer: number | undefined;

    async function read() {
      const revision = saveRevision.current;
      const signal = AbortSignal.any([request.signal, AbortSignal.timeout(5_000)]);
      try {
        const response = await fetch(url, { cache: 'no-store', signal });
        if (response.ok) {
          const next = await response.json() as Appearance;
          if (!signal.aborted && !pending.current && revision === saveRevision.current) {
            lastRefresh.current = refresh;
            setAppearance(current => current.theme === next.theme && current.accent === next.accent ? current : next);
            return;
          }
        }
      } catch {
        // A failed settings read is independent of server reachability.
      }
      if (!request.signal.aborted) {
        timer = window.setTimeout(read, document.visibilityState === 'hidden' ? 30_000 : 5_000);
      }
    }

    void read();
    return () => {
      request.abort();
      window.clearTimeout(timer);
    };
  }, [signedIn, saving, refresh]);

  async function saveAppearance(change: Partial<Appearance>) {
    if (pending.current) return;
    pending.current = true;
    saveRevision.current += 1;
    setSaving(true);
    try {
      const response = await csrfFetch(url, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(change),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      setAppearance(await response.json() as Appearance);
      appearanceChanges?.postMessage(null);
    } catch {
      notify('error', 'Could not save the server appearance.');
    } finally {
      pending.current = false;
      setSaving(false);
    }
  }

  return { appearance, saving, saveAppearance };
}
