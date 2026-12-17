import { useLayoutEffect, useRef, useState } from 'react';
import { csrfFetch } from './api';
import { useToast } from './Toast';

export type Appearance = { theme: 'yomi' | 'ink' | 'paper'; accent: 'default' | 'mint' | 'coral' };

const defaults: Appearance = { theme: 'yomi', accent: 'default' };
const url = '/api/appearance';

export function useAppearance(signedIn: boolean, onSignedOut: () => void) {
  const [appearance, setAppearance] = useState(defaults);
  const [saving, setSaving] = useState(false);
  const pending = useRef(false);
  const saveRevision = useRef(0);
  const notify = useToast();

  const visibleAppearance = signedIn ? appearance : defaults;
  useLayoutEffect(() => {
    document.documentElement.dataset.theme = visibleAppearance.theme;
    document.documentElement.dataset.accent = visibleAppearance.accent;
  }, [visibleAppearance]);

  async function refreshAppearance(signal: AbortSignal) {
    const revision = saveRevision.current;
    const duringSave = pending.current;
    const response = await fetch(url, { cache: 'no-store', signal });
    if (!response.ok) return false;
    const next = await response.json() as Appearance;
    if (!signal.aborted && !duringSave && revision === saveRevision.current) {
      setAppearance(current => current.theme === next.theme && current.accent === next.accent ? current : next);
    }
    return true;
  }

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
    } catch {
      notify('error', 'Could not save the server appearance.');
    } finally {
      pending.current = false;
      setSaving(false);
    }
  }

  return { appearance, saving, refreshAppearance, saveAppearance };
}
