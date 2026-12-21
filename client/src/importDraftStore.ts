export function createImportDraftStore<T extends { revision: string }>() {
  let drafts: Record<string, T> = {};
  const listeners = new Set<() => void>();

  function publish(next: Record<string, T>) {
    drafts = next;
    for (const listener of listeners) listener();
  }

  return {
    getSnapshot: () => drafts,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    replace(received: Record<string, T>) {
      const entries = Object.entries(received);
      let changed = entries.length !== Object.keys(drafts).length;
      const next: Record<string, T> = {};
      // A saved draft gets a new server revision. Keep unchanged snapshots stable for row subscribers.
      for (const [key, draft] of entries) {
        const old = drafts[key];
        if (old?.revision === draft.revision) next[key] = old;
        else { next[key] = draft; changed = true; }
      }
      if (changed) publish(next);
    },
    save(key: string, draft: T) {
      publish({ ...drafts, [key]: draft });
    },
    clear(key: string) {
      if (!Object.hasOwn(drafts, key)) return;
      const next = { ...drafts };
      delete next[key];
      publish(next);
    },
  };
}
