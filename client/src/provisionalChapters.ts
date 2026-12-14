// Keep the estimate independent of chapter identities, mappings and reading progress.
export function canPreviewChapters(total: number | null | undefined): total is number {
  return typeof total === 'number' && Number.isSafeInteger(total) && total > 0;
}

export function chapterRange(first: string, last: string, maximum: number, limit: number) {
  if (!/^\d+$/.test(first) || !/^\d+$/.test(last)) return null;
  const start = Number(first);
  const end = Number(last);
  if (!Number.isSafeInteger(start) || !Number.isSafeInteger(end) || start < 1 || end < start || end > maximum ||
    end - start + 1 > limit) return null;
  return { first: start, last: end, length: end - start + 1 };
}
