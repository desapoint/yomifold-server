import type { Layout } from './ReleaseLayoutEditor';

const savedLayouts = new WeakMap<Layout, { json: string; comparisons: WeakMap<Layout, boolean> }>();

export function releaseLayoutHasChanges(current: Layout, baseline: Layout | null) {
  if (!baseline) return true;
  if (current === baseline) return false;

  // Layout snapshots are immutable, including the ones held by undo and redo.
  let saved = savedLayouts.get(baseline);
  if (!saved) {
    saved = { json: JSON.stringify(baseline), comparisons: new WeakMap() };
    savedLayouts.set(baseline, saved);
  }
  const previous = saved.comparisons.get(current);
  if (previous !== undefined) return previous;
  const changed = JSON.stringify(current) !== saved.json;
  saved.comparisons.set(current, changed);
  return changed;
}
