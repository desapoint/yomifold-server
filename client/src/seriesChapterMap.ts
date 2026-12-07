import type { FileCoverageState } from './BulkFileCoverage';
import type { MangaDexChapter } from './ProviderReferenceDialogs';

export type Labels = { volume: string | null; chapters: string[] };
export type MapFile = {
  id: string; contentId: string | null; seriesKey: string; relativePath: string;
  pageCount: number | null; coverage?: FileCoverageState & { reviewed?: boolean; evidence?: Labels };
};
export type ChapterMapRow = { volume: string | null; chapter: string | null; provider: boolean; pageCounts: Set<number>; files: Set<string> };
export type FileMatch = { labels: Labels; pageCounts: number[]; conflict?: string };

function number(label: string | null) {
  return label && /^\d{1,6}(\.\d{1,6})?$/.test(label.trim()) ? String(Number(label)) : null;
}

export function localEvidence(file: MapFile): Labels {
  return file.coverage?.evidence ?? file.coverage?.suggestion ?? file.coverage ?? { volume: null, chapters: [] };
}

export function buildChapterMap(references: MangaDexChapter[], files: MapFile[]) {
  const rows = new Map<string, ChapterMapRow>();
  const providerByChapter = new Map<string, ChapterMapRow[]>();
  const providerVolumes = new Map<string, ChapterMapRow[]>();
  function row(volume: string | null, chapter: string | null) {
    const key = JSON.stringify([volume, chapter]);
    let current = rows.get(key);
    if (!current) {
      current = { volume, chapter, provider: false, pageCounts: new Set(), files: new Set() };
      rows.set(key, current);
    }
    return current;
  }

  for (const entry of references) {
    const volume = number(entry.volume) ?? (entry.volume?.trim() || null);
    const chapter = number(entry.chapter) ?? (entry.chapter?.trim() || null);
    const current = row(volume, chapter);
    if (!current.provider && chapter) {
      const existing = providerByChapter.get(chapter) ?? [];
      existing.push(current);
      providerByChapter.set(chapter, existing);
    }
    if (!current.provider && volume && number(volume)) {
      const members = providerVolumes.get(volume) ?? [];
      members.push(current);
      providerVolumes.set(volume, members);
    }
    current.provider = true;
    if (chapter && entry.pageCount) current.pageCounts.add(entry.pageCount);
  }

  for (const file of files) {
    if (!file.coverage || !file.contentId) continue;
    const { volume, chapters } = file.coverage;
    if (!chapters.length && volume) row(volume, null).files.add(file.id);
    for (const label of chapters) {
      const [volumeLabel, chapter] = label.includes(':') && file.coverage.multipleVolumes ? label.split(':', 2) : [volume, label];
      row(volumeLabel, chapter).files.add(file.id);
    }
  }

  const matches = new Map<string, FileMatch>();
  const byContent = new Map<string, MapFile[]>();
  for (const file of files) {
    if (!file.contentId || !file.coverage) continue;
    const existing = byContent.get(file.contentId) ?? [];
    existing.push(file);
    byContent.set(file.contentId, existing);
  }

  for (const copies of byContent.values()) {
    const candidates = copies.map(file => {
      const evidence = localEvidence(file);
      const labels = evidence.chapters.length || evidence.volume ? evidence : file.coverage!;
      return matchFile(labels, file.pageCount, providerByChapter, providerVolumes);
    });
    const distinct = new Set(candidates.map(match => JSON.stringify(match?.labels ?? null)));
    copies.forEach((file, index) => {
      const match = candidates[index];
      if (!match) return;
      matches.set(file.id, distinct.size > 1 ? { ...match, conflict: 'Identical copies have different numbering evidence.' } : match);
    });
  }

  return { rows: [...rows.values()], matches };
}

function matchFile(labels: Labels, localPages: number | null, providerByChapter: Map<string, ChapterMapRow[]>,
  providerVolumes: Map<string, ChapterMapRow[]>): FileMatch | undefined {
  const volume = number(labels.volume);
  const chapters = labels.chapters.map(number);
  if (!chapters.length) {
    const members = volume ? providerVolumes.get(volume) : undefined;
    if (!volume || !members) return;
    const pageCounts = combinedPages(members.map(entry => [...entry.pageCounts]));
    return withPageCheck({ volume, chapters: [] }, pageCounts, localPages);
  }
  if (!chapters.every(chapter => chapter !== null)) return;
  const matched = chapters.map(chapter => providerByChapter.get(chapter) ?? []);
  if (!matched.some(entries => entries.length > 0)) return;
  const volumes = new Set(matched.flatMap(entries => entries.map(entry => number(entry.volume))));
  const proposed = [...volumes][0];
  if (!proposed || volumes.size !== 1 || matched.some(entries => entries.length !== 1) || (volume && proposed !== volume)) {
    return { labels: { volume: volumes.size === 1 ? proposed ?? null : null, chapters }, pageCounts: [],
      conflict: 'MangaDex does not provide a single matching volume.' };
  }

  const counts = matched.map(entries => [...(entries[0]?.pageCounts ?? [])]);
  return withPageCheck({ volume: proposed, chapters }, combinedPages(counts), localPages);
}

function combinedPages(counts: number[][]) {
  return counts.length === 1 ? [...(counts[0] ?? [])].sort((a, b) => a - b) :
    counts.length > 0 && counts.every(options => options.length === 1)
      ? [counts.reduce((sum, options) => sum + (options[0] ?? 0), 0)] : [];
}

function withPageCheck(labels: Labels, pageCounts: number[], localPages: number | null): FileMatch {
  return { labels, pageCounts,
    ...(localPages && pageCounts.length > 0 && !pageCounts.includes(localPages) ? { conflict: 'Page counts differ.' } : {}) };
}
