// Shared values and write contract for focused, bulk and provider-assisted coverage edits.
export type CoverageNumbers = { volume: string | null; chapters: string[] };
export type FileCoverageState = CoverageNumbers & {
  multipleVolumes: boolean; revision: string; suggestion?: CoverageNumbers;
  reviewed?: boolean; evidence?: CoverageNumbers;
};
export type CoverageFile = {
  id: string; contentId: string | null; seriesKey: string; relativePath: string; coverage?: FileCoverageState;
};
export type CoverageFields = { volume: string; chapters: string };
export type CoverageTarget = { fileId: string; contentId: string; seriesKey: string; revision: string };
export type CoverageChange = CoverageTarget & { volume: string; chapters: string[] };
export type SeriesMapChange = { seriesKey: string; providerId: string; entries?: { chapter: string; volume: string }[] };

export function coverageLabels(numbers: CoverageNumbers): CoverageFields {
  return { volume: numbers.volume ?? '', chapters: numbers.chapters.join(', ') };
}

export function coverageTarget(file: CoverageFile): CoverageTarget | null {
  if (!file.contentId || !file.coverage) return null;
  return { fileId: file.id, contentId: file.contentId, seriesKey: file.seriesKey, revision: file.coverage.revision };
}

export function coverageChange(target: CoverageTarget, fields: CoverageFields): CoverageChange {
  return { fileId: target.fileId, contentId: target.contentId, seriesKey: target.seriesKey, revision: target.revision,
    volume: fields.volume.trim(), chapters: fields.chapters.split(/[,\n]/).map(value => value.trim()).filter(Boolean) };
}
