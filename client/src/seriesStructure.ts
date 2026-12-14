import type { CoverageFile, CoverageNumbers } from './fileCoverage';
import { canonicalNumericLabel as number, comparePublicationLabels as compare } from './publicationLabelOrder.ts';

export type MapFile = CoverageFile & { pageCount: number | null };
export type ChapterVolume = { chapter: string; volume: string };
export type StructureEdition = { id: string; edition: string; volume: string; chapters: string[]; contentIds: string[]; absoluteNumbering?: boolean };
export type StructureChapter = {
  label: string; volume: string | null; volumeOptions: string[]; sources: Set<string>;
  files: Set<string>; reviewedVolumes: Set<string>; localVolumes: Set<string>; editionVolumes: Set<string>;
};
export type StructureVolume = {
  volume: string; sources: Set<string>; chapters: StructureChapter[]; conflicts: StructureChapter[];
  files: Set<string>; editions: StructureEdition[];
};

function key(label: string) { return number(label) ?? label.trim().toLowerCase(); }

export function localEvidence(file: MapFile): CoverageNumbers {
  return file.coverage?.evidence ?? file.coverage?.suggestion ?? file.coverage ?? { volume: null, chapters: [] };
}

// A reported chapter count is intentionally not an input. Only explicit labels
// establish known chapters; non-absolute edition numbering remains separate.
export function buildSeriesStructure({ reviewed, editions, files, indexedVolumes, totalVolumes, catalogChapters = [] }: {
  reviewed: ChapterVolume[]; editions: StructureEdition[]; files: MapFile[];
  indexedVolumes: string[]; totalVolumes: number | null;
  catalogChapters?: { chapter: string; volume: string | null; contentId: string | null }[];
}) {
  const volumes = new Map<string, StructureVolume>();
  const chapters = new Map<string, StructureChapter>();
  const unassignedFiles = new Set<string>();
  const filesWithoutVolume = new Map<string, Set<string>>();

  function volumeRecord(label: string, source: string) {
    const volume = number(label) ?? label.trim();
    let entry = volumes.get(volume);
    if (!entry) {
      entry = { volume, sources: new Set(), chapters: [], conflicts: [], files: new Set(), editions: [] };
      volumes.set(volume, entry);
    }
    entry.sources.add(source);
    return entry;
  }
  function chapterRecord(label: string, source: string) {
    let entry = chapters.get(key(label));
    if (!entry) {
      entry = { label: number(label) ?? label.trim(), volume: null, volumeOptions: [], sources: new Set(),
        files: new Set(), reviewedVolumes: new Set(), localVolumes: new Set(), editionVolumes: new Set() };
      chapters.set(key(label), entry);
    }
    entry.sources.add(source);
    return entry;
  }
  if (totalVolumes !== null && Number.isSafeInteger(totalVolumes) && totalVolumes > 0 && totalVolumes <= 100000)
    for (let index = 1; index <= totalVolumes; index++) volumeRecord(String(index), 'Reported volume total');
  for (const label of indexedVolumes) if (label.trim()) volumeRecord(label, 'Catalog');
  for (const item of reviewed) {
    if (!item.chapter.trim() || !item.volume.trim()) continue;
    const volume = volumeRecord(item.volume, 'Manual assignment').volume;
    chapterRecord(item.chapter, 'Manual assignment').reviewedVolumes.add(volume);
  }
  const editionFiles = new Set<string>();
  const byContent = new Map<string, string[]>();
  for (const file of files) if (file.contentId) {
    const ids = byContent.get(file.contentId) ?? [];
    ids.push(file.id);
    byContent.set(file.contentId, ids);
  }
  for (const edition of editions) {
    if (!edition.volume.trim()) continue;
    const record = volumeRecord(edition.volume, 'Reviewed edition');
    record.editions.push(edition);
    for (const contentId of edition.contentIds)
      for (const id of byContent.get(contentId) ?? []) { record.files.add(id); editionFiles.add(id); }
    if (edition.absoluteNumbering)
      for (const chapter of edition.chapters)
        if (chapter.trim()) chapterRecord(chapter, 'Reviewed edition').editionVolumes.add(record.volume);
  }
  for (const file of files) {
    if (!file.contentId || !file.coverage) { if (!editionFiles.has(file.id)) unassignedFiles.add(file.id); continue; }
    const coverage = file.coverage;
    const defaultVolume = coverage.volume?.trim() ? number(coverage.volume) ?? coverage.volume.trim() : null;
    if (defaultVolume) volumeRecord(defaultVolume, 'Local coverage').files.add(file.id);
    let hasLabel = !!defaultVolume;
    for (const raw of coverage.chapters) {
      const separator = coverage.multipleVolumes ? raw.indexOf(':') : -1;
      const explicit = separator > 0 ? number(raw.slice(0, separator)) : null;
      const label = (explicit ? raw.slice(separator + 1) : raw).trim();
      if (!label) continue;
      hasLabel = true;
      const entry = chapterRecord(label, 'Local coverage');
      entry.files.add(file.id);
      const volume = explicit ?? defaultVolume;
      if (volume) {
        entry.localVolumes.add(volume);
        volumeRecord(volume, 'Local coverage').files.add(file.id);
      } else {
        const pending = filesWithoutVolume.get(key(label)) ?? new Set<string>();
        pending.add(file.id);
        filesWithoutVolume.set(key(label), pending);
      }
    }
    if (!hasLabel && !editionFiles.has(file.id)) unassignedFiles.add(file.id);
  }
  for (const { chapter, volume, contentId } of catalogChapters) {
    const existing = chapters.get(key(chapter));
    if (existing && (volume === null || existing.localVolumes.has(volume) || existing.reviewedVolumes.has(volume) ||
      existing.editionVolumes.has(volume))) continue;
    const entry = chapterRecord(chapter, 'Chapter catalog');
    const locationIds = contentId ? byContent.get(contentId) ?? [] : [];
    for (const id of locationIds) { entry.files.add(id); unassignedFiles.delete(id); }
    if (volume !== null) {
      const record = volumeRecord(volume, 'Chapter catalog');
      entry.localVolumes.add(record.volume);
      for (const id of locationIds) record.files.add(id);
    }
  }
  const unassignedChapters: StructureChapter[] = [];
  for (const entry of [...chapters.values()].sort((a, b) => compare(a.label, b.label))) {
    const choices = entry.reviewedVolumes.size ? entry.reviewedVolumes : new Set([...entry.editionVolumes, ...entry.localVolumes]);
    entry.volumeOptions = [...choices].sort(compare);
    if (entry.volumeOptions.length === 1) {
      entry.volume = entry.volumeOptions[0]!;
      const volume = volumes.get(entry.volume)!;
      volume.chapters.push(entry);
      for (const file of filesWithoutVolume.get(key(entry.label)) ?? []) volume.files.add(file);
    } else {
      unassignedChapters.push(entry);
      for (const choice of entry.volumeOptions) volumes.get(choice)?.conflicts.push(entry);
    }
  }
  return { volumes: [...volumes.values()].sort((a, b) => compare(a.volume, b.volume)),
    knownChapterLabels: chapters.size, unassignedChapters, unassignedFiles };
}
