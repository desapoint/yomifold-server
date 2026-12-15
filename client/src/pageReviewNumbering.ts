import { canonicalNumericLabel } from './publicationLabelOrder.ts';

export type ChapterStart = { file: string; index: number; chapter: string };
export type ChapterRenumbering = ChapterStart & { label: string };
const scale = 1_000_000;
const limit = scale * scale;

function units(label: string) {
  const [whole = '', decimal = ''] = label.split('.');
  return Number(whole) * scale + Number(decimal.padEnd(6, '0'));
}

function labelFor(value: number) {
  const whole = Math.floor(value / scale);
  const decimal = String(value % scale).padStart(6, '0').replace(/0+$/, '');
  return decimal ? `${whole}.${decimal}` : String(whole);
}

export function planPageRenumbering(starts: ChapterStart[], index: number, label: string, shift: boolean):
  { changes: ChapterRenumbering[]; restart: boolean; error?: string } {
  const selected = starts[index];
  const next = canonicalNumericLabel(label);
  if (!selected || next === null) return { changes: [], restart: false, error: 'Enter a chapter number.' };
  const changes: ChapterRenumbering[] = [{ ...selected, label: next }];
  let restart = false;
  if (shift) {
    const original = units(selected.chapter);
    const destination = units(next);
    const originalWhole = Math.floor(original / scale) * scale;
    const destinationWhole = Math.floor(destination / scale) * scale;
    const delta = destinationWhole - originalWhole;
    const following: ChapterStart[] = [];
    let previous = original;
    for (const start of starts.slice(index + 1)) {
      const value = units(start.chapter);
      if (value <= previous) { restart = true; break; }
      following.push(start);
      previous = value;
    }

    // Keep decimal suffixes when they fit. If the new number takes their place,
    // spread the intervening decimals between it and the next whole chapter.
    const compressDecimals = following[0] && units(following[0].chapter) + delta <= destination;
    let assigned = destination;
    for (const start of following) {
      const value = units(start.chapter);
      const beforeNextWhole = value < originalWhole + scale;
      let moved = value + delta;
      if (compressDecimals && beforeNextWhole) {
        const previousRoom = originalWhole + scale - original;
        const availableRoom = destinationWhole + scale - destination;
        const scaledOffset = Math.floor((value - original) * availableRoom / previousRoom);
        moved = Math.max(assigned + 1, destination + scaledOffset);
      }
      if (moved <= assigned || moved >= limit || (beforeNextWhole && moved >= destinationWhole + scale))
        return { changes: [], restart, error: 'The following numbers do not fit. Try a different number or rename this chapter only.' };
      assigned = moved;
      if (moved !== value) changes.push({ ...start, label: labelFor(moved) });
    }
    const preceding = starts[index - 1];
    if (preceding && (preceding.file === selected.file || units(preceding.chapter) < original) && units(preceding.chapter) >= destination)
      return { changes: [], restart, error: 'Choose a number after the preceding chapter in this file.' };
  }

  const edited = new Map<string, Map<number, string>>();
  for (const change of changes) {
    const file = edited.get(change.file) ?? new Map<number, string>();
    edited.set(change.file, file);
    file.set(change.index, change.label);
  }
  const used = new Map<string, Set<string>>();
  for (const start of starts) {
    const file = edited.get(start.file);
    if (!file) continue;
    const current = file.get(start.index) ?? start.chapter;
    const labels = used.get(start.file) ?? new Set<string>();
    if (labels.has(current)) return { changes: [], restart, error: `Chapter ${current} already exists in this file.` };
    used.set(start.file, labels);
    labels.add(current);
  }
  return { changes, restart };
}


export function planPageInsertion(starts: ChapterStart[], index: number, label: string, shift: boolean):
  ReturnType<typeof planPageRenumbering> {
  const next = canonicalNumericLabel(label);
  if (next === null) return { changes: [], restart: false, error: 'Enter a chapter number.' };
  const before = canonicalNumericLabel(starts[index - 1]?.chapter ?? null);
  const after = canonicalNumericLabel(starts[index]?.chapter ?? null);
  const destination = units(next);
  if (after === null || before !== null && units(after) <= units(before) || destination < units(after))
    return { changes: [], restart: false };

  const first = units(after);
  if (!shift) return { changes: [], restart: false,
    error: `Enter a number before Chapter ${after} or shift the following chapters.` };
  const moved = first + (Math.floor((destination - first) / scale) + 1) * scale;
  if (moved >= limit) return { changes: [], restart: false,
    error: 'The following numbers do not fit. Try a different chapter number.' };
  return planPageRenumbering(starts, index, labelFor(moved), true);
}
