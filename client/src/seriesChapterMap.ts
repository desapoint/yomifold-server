import type { FileCoverageState } from './BulkFileCoverage';

export type MangaDexChapter = {
  id: string; volume: string | null; chapter: string | null; title: string | null; language: string | null; groups: string[]; pageCount: number | null;
};
export type MangaDexPage = { offset: number; limit: number; total: number; items: MangaDexChapter[] };

export type ChapterVolume = { chapter: string; volume: string };
export type Labels = { volume: string | null; chapters: string[] };
export type MapFile = {
  id: string; contentId: string | null; seriesKey: string; relativePath: string;
  pageCount: number | null; coverage?: FileCoverageState & { reviewed?: boolean; evidence?: Labels };
};
export type ChapterMapRow = { volume: string | null; chapter: string | null; provider: boolean; pageCounts: Set<number>; files: Set<string> };
export const mismatchDescriptions = {
  pages: 'Different page counts',
  saved: 'Different saved coverage',
  copies: 'Identical files with different numbering',
  volume: 'Different local and MangaDex volumes',
  ambiguous: 'Chapters listed in multiple volumes',
  missing: 'Chapters missing from the MangaDex volume map',
  multiple: 'Chapter ranges that span volumes',
} as const;
export type Mismatch = keyof typeof mismatchDescriptions;
export type FileMatch = { labels: Labels; pageCounts: number[]; mismatches: Mismatch[]; volumeOptions?: string[]; splitVolumes?: boolean; listedChapters?: string[] };

function number(label: string | null) {
  return label && /^0*\d{1,6}(\.\d{1,6})?$/.test(label.trim()) ? String(Number(label)) : null;
}

export function chapterReferenceKey(label: string) {
  return number(label) ?? label.trim().toLowerCase();
}

export function localEvidence(file: MapFile): Labels {
  return file.coverage?.evidence ?? file.coverage?.suggestion ?? file.coverage ?? { volume: null, chapters: [] };
}

export function mangaDexVolumeEntries(references: MangaDexChapter[]): ChapterVolume[] {
  const candidates = new Map<string, Set<string>>();
  for (const reference of references) {
    const chapter = number(reference.chapter);
    const volume = number(reference.volume);
    if (!chapter || !volume) continue;
    const volumes = candidates.get(chapter) ?? new Set();
    volumes.add(volume);
    candidates.set(chapter, volumes);
  }
  return [...candidates].flatMap(([chapter, volumes]) => volumes.size === 1
    ? [{ chapter, volume: [...volumes][0]! }] : []);
}

export function effectiveChapterVolumes(entries: ChapterVolume[], reviewed: ChapterVolume[]) {
  const result = new Map(entries.map(entry => [entry.chapter, entry.volume]));
  const byChapter = new Map<string, Set<string>>();
  for (const entry of reviewed) {
    const volumes = byChapter.get(entry.chapter) ?? new Set();
    volumes.add(entry.volume);
    byChapter.set(entry.chapter, volumes);
  }
  for (const [chapter, volumes] of byChapter) {
    if (volumes.size === 1) result.set(chapter, [...volumes][0]!);
    else result.delete(chapter);
  }
  return result;
}

export function seriesChapterRanges(volumes: ReadonlyMap<string, string>) {
  const byVolume = new Map<string, number[]>();
  for (const [chapter, volume] of volumes) {
    const label = number(chapter);
    if (label === null) continue;
    const chapters = byVolume.get(volume) ?? [];
    chapters.push(Number(label));
    byVolume.set(volume, chapters);
  }

  return new Map([...byVolume].map(([volume, chapters]) => [volume, formatChapterRanges(chapters)]));
}

function formatChapterRanges(chapters: number[]) {
  const sorted = [...new Set(chapters)].sort((left, right) => left - right);
  const ranges: string[] = [];
  let start = sorted[0]!;
  let end = start;
  for (const next of sorted.slice(1)) {
    if (Number.isInteger(end) && next === end + 1) {
      end = next;
    } else {
      ranges.push(start === end ? String(start) : `${start}-${end}`);
      start = end = next;
    }
  }
  if (sorted.length) ranges.push(start === end ? String(start) : `${start}-${end}`);
  return ranges.join(', ');
}

export function mangaDexListedRange(match: FileMatch) {
  return match.listedChapters?.length ? formatChapterRanges(match.listedChapters.map(Number)) : undefined;
}

export function matchOverrideChapters(match: FileMatch, volumes: ReadonlyMap<string, string>) {
  if ((match.mismatches.includes('ambiguous') || match.mismatches.includes('saved')) &&
      match.listedChapters?.some(chapter => volumes.get(chapter) !== match.labels.volume))
    return mangaDexListedRange(match);
}

export function inheritedFileVolume(labels: Labels, volumes: ReadonlyMap<string, string>) {
  if (labels.volume || !labels.chapters.length) return labels.volume;
  const distinct = new Set(labels.chapters.map(chapter => volumes.get(chapter)));
  return distinct.size === 1 ? [...distinct][0] ?? null : null;
}

export function buildChapterMap(references: MangaDexChapter[], files: MapFile[], inherited: ReadonlyMap<string, string> = new Map(), reviewed: ChapterVolume[] = []) {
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

  for (const entry of reviewed) row(entry.volume, entry.chapter);

  for (const file of files) {
    if (!file.coverage || !file.contentId) continue;
    const { volume, chapters } = file.coverage;
    if (!chapters.length && volume) row(volume, null).files.add(file.id);
    for (const label of chapters) {
      const [volumeLabel, chapter] = label.includes(':') && file.coverage.multipleVolumes ? label.split(':', 2) : [volume, label];
      row(volumeLabel ?? (chapter ? inherited.get(chapter) ?? null : null), chapter).files.add(file.id);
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
      return matchFile(labels, file.pageCount, providerByChapter, providerVolumes, inherited);
    });
    const distinct = new Set(candidates.map(match => JSON.stringify(match?.labels ?? null)));
    copies.forEach((file, index) => {
      const match = candidates[index];
      if (!match) return;
      const saved = file.coverage;
      const differsFromSaved = saved?.reviewed && (saved.volume !== match.labels.volume ||
        saved.chapters.length !== match.labels.chapters.length || saved.chapters.some(chapter => !match.labels.chapters.includes(chapter)));
      const mismatches = [...match.mismatches];
      if (distinct.size > 1) mismatches.push('copies');
      const differsFromSeries = !!match.labels.volume && (match.listedChapters ?? match.labels.chapters).some(chapter =>
        inherited.has(chapter) && inherited.get(chapter) !== match.labels.volume);
      if (differsFromSaved || differsFromSeries) mismatches.push('saved');
      matches.set(file.id, { ...match, mismatches });
    });
  }

  return { rows: [...rows.values()], matches };
}

function matchFile(labels: Labels, localPages: number | null, providerByChapter: Map<string, ChapterMapRow[]>,
  providerVolumes: Map<string, ChapterMapRow[]>, inherited: ReadonlyMap<string, string>): FileMatch | undefined {
  const volume = number(labels.volume);
  const chapters = labels.chapters.map(number);
  if (!chapters.length) {
    const members = volume ? providerVolumes.get(volume) : undefined;
    if (!volume || !members) return;
    const pageCounts = combinedPages(members.map(entry => [...entry.pageCounts]));
    const listedChapters = members.flatMap(entry => number(entry.chapter) ?? []);
    const ambiguous = listedChapters.some(chapter => !inherited.has(chapter) &&
      (providerByChapter.get(chapter)?.filter(entry => number(entry.volume) !== null).length ?? 0) > 1);
    return { ...withPageCheck({ volume, chapters: [] }, pageCounts, localPages, ambiguous ? ['ambiguous'] : []), listedChapters };
  }
  if (!chapters.every(chapter => chapter !== null)) return;
  const matched = chapters.map(chapter => providerByChapter.get(chapter) ?? []);
  if (!matched.some(entries => entries.length > 0)) return;
  const volumeSets = matched.map(entries => [...new Set(entries.flatMap(entry => number(entry.volume) ?? []))]);
  const known = volumeSets.filter(options => options.length > 0);
  const shared = (known[0] ?? []).filter(candidate => known.every(options => options.includes(candidate)));
  const proposed = shared.length === 1 ? shared[0] : volume && shared.includes(volume) ? volume : null;
  const splitVolumes = !shared.length && volumeSets.every(options => options.length === 1);
  const mismatches: Mismatch[] = [];
  if (volumeSets.some(options => options.length > 1) || (!shared.length && !splitVolumes)) mismatches.push('ambiguous');
  if (volumeSets.some(options => !options.length)) mismatches.push('missing');
  if (splitVolumes) mismatches.push('multiple');
  if (volume && proposed && volume !== proposed) mismatches.push('volume');
  const chapterLabels = splitVolumes ? chapters.map((chapter, index) => `${volumeSets[index]?.[0]}:${chapter}`) : chapters;
  const counts = matched.map(entries => [...new Set(entries
    .filter(entry => !proposed || number(entry.volume) === proposed)
    .flatMap(entry => [...entry.pageCounts]))]);
  return {
    ...withPageCheck({ volume: proposed ?? null, chapters: chapterLabels }, combinedPages(counts), localPages, mismatches),
    ...(shared.length > 1 ? { volumeOptions: shared } : {}),
    ...(splitVolumes ? { splitVolumes } : {}),
  };
}

function combinedPages(counts: number[][]) {
  return counts.length === 1 ? [...(counts[0] ?? [])].sort((a, b) => a - b) :
    counts.length > 0 && counts.every(options => options.length === 1)
      ? [counts.reduce((sum, options) => sum + (options[0] ?? 0), 0)] : [];
}

function withPageCheck(labels: Labels, pageCounts: number[], localPages: number | null, mismatches: Mismatch[] = []): FileMatch {
  return { labels, pageCounts, mismatches: localPages && pageCounts.length > 0 && !pageCounts.includes(localPages)
    ? [...mismatches, 'pages'] : mismatches };
}

export function allowedMatch(match: FileMatch | undefined, allowed: ReadonlySet<Mismatch>, selectedVolume: string): Labels | null {
  if (!match || !match.mismatches.every(kind => allowed.has(kind))) return null;
  if (match.labels.volume || match.splitVolumes) return match.labels;
  const volume = number(selectedVolume);
  return volume && match.volumeOptions?.includes(volume) ? { ...match.labels, volume } : null;
}
