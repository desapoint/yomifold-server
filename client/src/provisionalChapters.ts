// Keep the estimate independent of chapter identities, mappings and reading progress.
export function canPreviewChapters(total: number | null | undefined): total is number {
  return typeof total === 'number' && Number.isSafeInteger(total) && total > 0;
}

const chaptersPerPage = 48;

export function provisionalChapterPage(total: number | null | undefined, requestedPage: number) {
  if (!canPreviewChapters(total)) return null;
  const pageCount = Math.ceil(total / chaptersPerPage);
  const page = Number.isSafeInteger(requestedPage) ? Math.min(Math.max(0, requestedPage), pageCount - 1) : 0;
  const first = page * chaptersPerPage + 1;
  const last = Math.min(first + chaptersPerPage - 1, total);
  return { page, pageCount, first, last };
}
