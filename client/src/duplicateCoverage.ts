import { comparePublicationLabels } from './publicationLabelOrder.ts';

export type Chapter = { volume: string | null; chapter: string; source?: string; canonicalId?: string };
export type CoverageFile = {
  rootId: string; fileId: string; seriesKey?: string; relativePath: string; fullPath: string; format: string; size: number;
  sha256: string | null; volume: string | null; volumeArchive: boolean; hasCover: boolean; seriesCoverKey: string | null; quarantineBlock?: string | null; chapters: Chapter[];
};
export type CoverageState = 'matching' | 'multiple' | 'single' | 'missing';
type Cell = { key: string; files: CoverageFile[]; state: CoverageState };
export type CoverageChapter = Cell & Chapter & { kind: 'chapter' };
export type CoverageVolume = Cell & { kind: 'volume'; volume: string };
export type CoverageCell = CoverageChapter | CoverageVolume;

export const coverageLabels: Record<CoverageState, string> = {
  matching: 'Same indexed bytes', multiple: 'Different releases', single: 'One indexed file', missing: 'No indexed file',
};

const coveragePalette = [
  [61, 0.23, 275], [87, 0.18, 95], [64, 0.22, 28], [75, 0.15, 215],
  [81, 0.20, 134], [72, 0.23, 335], [75, 0.18, 57], [51, 0.17, 252],
] as const;
const paletteDistances = coveragePalette.map(([lightness, chroma, hue]) =>
  coveragePalette.map(([otherLightness, otherChroma, otherHue]) =>
    ((lightness - otherLightness) / 100) ** 2 + chroma ** 2 + otherChroma ** 2 -
    2 * chroma * otherChroma * Math.cos((hue - otherHue) * Math.PI / 180)));

export const chapterKey = (chapter: Chapter) => chapter.canonicalId ?? chapterTuple(chapter);
const chapterTuple = (chapter: Chapter) => `${chapter.volume ?? ''}:${chapter.chapter}`;
const volumeKey = (volume: string) => `volume/${volume}`;
export const coverageNumber = (cell: CoverageCell) => cell.kind === 'volume' ? cell.volume : cell.chapter;
export const coverageTitle = (cell: CoverageCell) => cell.kind === 'volume' ? `Volume ${cell.volume}` :
  `Chapter ${cell.chapter}${cell.volume ? ` · Vol. ${cell.volume}` : ''}`;
export const coverageStatus = (state: CoverageState, kind: CoverageCell['kind']) =>
  kind === 'volume' && state === 'multiple' ? 'Multiple indexed files' : coverageLabels[state];
export const fileName = (file: CoverageFile) => file.relativePath.split('/').at(-1) ?? file.relativePath;
export const isBundle = (file: CoverageFile) => file.volumeArchive || file.chapters.length > 1;
export const fileKind = (file: CoverageFile) => isBundle(file) ? 'Volume or bundle' : file.chapters.length ? 'Single chapter' : 'Coverage unknown';
export const filePattern = (file: CoverageFile) => !isBundle(file) && file.chapters.length === 1 ? 'striped' : 'solid';

export function byteGroups(files: CoverageFile[]) {
  const byHash = new Map<string, CoverageFile[]>();
  for (const file of files) {
    if (!file.sha256) continue;
    const key = `${file.sha256}:${file.size}`;
    const matches = byHash.get(key);
    if (matches) matches.push(file);
    else byHash.set(key, [file]);
  }
  return [...byHash.values()].filter((matches): matches is [CoverageFile, CoverageFile, ...CoverageFile[]] => matches.length > 1);
}

export function chapterCoverage(files: CoverageFile[], expected: Chapter[]): CoverageChapter[] {
  const map = new Map<string, { chapter: Chapter; files: CoverageFile[] }>();
  const observed = new Set<string>();
  for (const file of files) {
    for (const chapter of file.chapters) {
      const key = chapterKey(chapter);
      observed.add(chapterTuple(chapter));
      const entry = map.get(key);
      if (entry) {
        if (entry.files.at(-1)?.fileId !== file.fileId) entry.files.push(file);
      } else map.set(key, { chapter, files: [file] });
    }
  }
  for (const chapter of expected) {
    const key = chapterKey(chapter);
    if (!map.has(key) && (chapter.canonicalId || !observed.has(chapterTuple(chapter)))) map.set(key, { chapter, files: [] });
  }
  return [...map].map(([key, entry]): CoverageChapter => ({ ...entry.chapter, kind: 'chapter', key, files: entry.files,
    state: cellState(entry.files),
  })).sort((a, b) => comparePublicationLabels(a.chapter, b.chapter) ||
    comparePublicationLabels(a.volume ?? '', b.volume ?? ''));
}

function indexedVolumes(file: CoverageFile) {
  const mapped = file.chapters.flatMap(chapter => chapter.volume ? [chapter.volume] : []);
  return new Set(mapped.length ? mapped : file.volume ? [file.volume] : []);
}

function cellState(files: CoverageFile[]): CoverageState {
  return byteGroups(files).length ? 'matching' : files.length > 1 ? 'multiple' : files.length ? 'single' : 'missing';
}

export function volumeCoverage(files: CoverageFile[], expected: Chapter[]): CoverageVolume[] {
  const byVolume = new Map<string, CoverageFile[]>();
  for (const chapter of expected) {
    if (chapter.volume) byVolume.set(chapter.volume, []);
  }
  for (const file of files) {
    for (const volume of indexedVolumes(file)) {
      const matches = byVolume.get(volume);
      if (matches) matches.push(file);
      else byVolume.set(volume, [file]);
    }
  }
  return [...byVolume].map(([volume, matches]): CoverageVolume => ({
    kind: 'volume', volume, key: volumeKey(volume), files: matches, state: cellState(matches),
  })).sort((a, b) => comparePublicationLabels(a.volume, b.volume));
}

function coverageColor(index: number) {
  const swatch = coveragePalette[index];
  if (swatch) {
    const [lightness, chroma, hue] = swatch;
    return `oklch(${lightness}% ${chroma} ${hue})`;
  }
  const hue = ((index - coveragePalette.length) * 137.508) % 360;
  return `oklch(${index % 2 ? 86 : 64}% 0.16 ${hue})`;
}

export function fileColors(files: CoverageFile[], kind: CoverageCell['kind']) {
  const colors = new Map<string, string>();
  const usedByChapter = new Map<string, Set<number>>();
  const nextStandalone = new Map<string, number>();
  // Also separate nearby bundles that do not share a chapter.
  const recent: number[] = [];
  for (const file of files) {
    if (kind === 'chapter' && !isBundle(file)) {
      const chapter = file.chapters[0];
      if (chapter) {
        const key = chapterKey(chapter);
        const index = nextStandalone.get(key) ?? 0;
        colors.set(file.fileId, coverageColor(index));
        nextStandalone.set(key, index + 1);
      } else colors.set(file.fileId, 'var(--palette-muted)');
      continue;
    }
    const keys = kind === 'volume' ? [...indexedVolumes(file)].map(volumeKey) : file.chapters.map(chapterKey);
    const used = new Set(keys.flatMap(key => [...(usedByChapter.get(key) ?? [])]));
    const neighbors = [...new Set([...used, ...recent])].filter(index => index < coveragePalette.length);
    let index: number = coveragePalette.length;
    let bestDistance = -1;
    for (const [candidate, distances] of paletteDistances.entries()) {
      if (used.has(candidate)) continue;
      const distance = Math.min(...neighbors.map(neighbor => distances[neighbor]!));
      if (distance > bestDistance) {
        index = candidate;
        bestDistance = distance;
      }
    }
    if (index < coveragePalette.length) {
      recent.push(index);
      if (recent.length > 3) recent.shift();
    } else while (used.has(index)) index++;
    colors.set(file.fileId, coverageColor(index));
    for (const key of keys) {
      const prior = usedByChapter.get(key);
      if (prior) prior.add(index);
      else usedByChapter.set(key, new Set([index]));
    }
  }
  return colors;
}

function sameChapterList(a: CoverageFile, b: CoverageFile) {
  if (a.chapters.length !== b.chapters.length) return false;
  const chapters = new Set(a.chapters.map(chapterTuple));
  return b.chapters.every(chapter => chapters.has(chapterTuple(chapter)));
}

export function sameVolume(a: CoverageFile, b: CoverageFile) {
  return a.volume !== null && a.volume === b.volume && isBundle(a) && isBundle(b);
}

export function matchingCoverage(a: CoverageFile, b: CoverageFile) {
  const format = (extension: string) => extension === 'cbz' ? 'zip' : extension === 'cbr' ? 'rar' : extension;
  return format(a.format) === format(b.format) && a.volume === b.volume &&
    a.volumeArchive === b.volumeArchive && sameChapterList(a, b);
}
