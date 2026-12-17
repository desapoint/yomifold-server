import { createContext, useCallback, useContext, useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { csrfFetch } from './api';
import { Select } from './Select';
import { useToast } from './Toast';

const sizes = ['50', '100', '200', '500'] as const;
type PageSizeOption = typeof sizes[number];
const preferencesUrl = '/api/library/preferences';
const PageSizeContext = createContext({ pageSize: 50, ready: false, saving: false, save: async (_value: PageSizeOption) => {} });

export function PageSizeProvider({ children, onSignedOut }: { children: ReactNode; onSignedOut: () => void }) {
  const [pageSize, setPageSize] = useState(50);
  const [ready, setReady] = useState(false);
  const [saving, setSaving] = useState(false);
  const notify = useToast();

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      try {
        const response = await fetch(preferencesUrl, { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        const preferences = await response.json() as { pageSize: number };
        if (!request.signal.aborted) setPageSize(preferences.pageSize);
      } catch {
        if (!request.signal.aborted) notify('error', 'Could not load the items-per-page setting.');
      } finally {
        if (!request.signal.aborted) setReady(true);
      }
    }
    void load();
    return () => request.abort();
  }, [notify, onSignedOut]);

  async function save(value: PageSizeOption) {
    const count = Number(value);
    if (saving || !ready || count === pageSize) return;
    setSaving(true);
    try {
      const response = await csrfFetch(preferencesUrl, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pageSize: count }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      setPageSize(count);
    } catch {
      notify('error', 'Could not save the items-per-page setting.');
    } finally {
      setSaving(false);
    }
  }

  return <PageSizeContext value={{ pageSize, ready, saving, save }}>{children}</PageSizeContext>;
}

export function PageSizeSetting() {
  const { pageSize, ready, saving, save } = useContext(PageSizeContext);
  return <Select label="Items per page" value={String(pageSize) as PageSizeOption} disabled={!ready || saving}
    options={sizes.map(value => ({ value, label: value }))} onChange={value => void save(value)} />;
}

export function usePageSize() {
  return useContext(PageSizeContext).pageSize;
}

export function usePageOffset(scope = '') {
  const pageSize = usePageSize();
  const [position, setPosition] = useState({ pageSize, scope, offset: 0 });
  const matches = position.pageSize === pageSize && position.scope === scope;
  const offset = matches ? position.offset : 0;
  if (!matches) setPosition({ pageSize, scope, offset: 0 });
  const setOffset = useCallback((next: number | ((offset: number) => number)) => {
    setPosition(current => {
      const matches = current.pageSize === pageSize && current.scope === scope;
      const offset = typeof next === 'number' ? next : next(matches ? current.offset : 0);
      return matches && current.offset === offset ? current : { pageSize, scope, offset };
    });
  }, [pageSize, scope]);
  return { offset, setOffset, pageSize };
}
