export type FolderRange = { id: string; name: string; first: number; last: number; children: FolderRange[] };

export type MappingRowPosition = {
  key: string;
  file: string;
  estimatedHeight: number;
  gap: number;
  first?: number;
  end?: number;
};

export type PreviewRow = MappingRowPosition & (
  { kind: 'file' | 'loading' } |
  { kind: 'folder'; folder: FolderRange } |
  { kind: 'pages'; first: number; end: number }
);

export function previewRows(files: { id: string }[], archives: Record<string, { paths: string[] }>,
  folders: Record<string, { starts: Map<number, FolderRange[]> }>,
  columns: number, width: number, rem: number) {
  const rows: PreviewRow[] = [];
  const fileRanges = new Map<string, { start: number; end: number }>();
  const gap = .75 * rem;
  const tileWidth = Math.max(0, (width - (columns - 1) * gap) / columns);
  const pageRowHeight = tileWidth * 4 / 3 + 6 * rem;
  for (const file of files) {
    const start = rows.length;
    rows.push({ key: file.id, file: file.id, kind: 'file', estimatedHeight: 4 * rem, gap });
    const archive = archives[file.id];
    if (!archive) {
      rows.push({ key: `${file.id}:loading`, file: file.id, kind: 'loading', estimatedHeight: 13 * rem, gap });
    } else {
      const breaks = folders[file.id]?.starts;
      for (let page = 0; page < archive.paths.length;) {
        for (const folder of breaks?.get(page) ?? []) {
          rows.push({ key: `${file.id}:folder:${folder.id}`, file: file.id, kind: 'folder', folder,
            estimatedHeight: 4 * rem, gap });
        }
        const first = page++;
        while (page < archive.paths.length && page - first < columns && !breaks?.has(page)) page++;
        rows.push({ key: `${file.id}:pages:${first}-${page}`, file: file.id, kind: 'pages',
          first, end: page, estimatedHeight: pageRowHeight, gap });
      }
    }
    rows[rows.length - 1]!.gap = 2 * gap;
    fileRanges.set(file.id, { start, end: rows.length });
  }
  return { rows, fileRanges };
}

function rowAt(offsets: number[], position: number) {
  let low = 0, high = offsets.length - 1;
  while (low + 1 < high) {
    const middle = Math.floor((low + high) / 2);
    if (offsets[middle]! <= position) low = middle;
    else high = middle;
  }
  return low;
}

export function mappingRowWindow(offsets: number[], top: number, height: number) {
  const buffer = height / 2;
  const start = rowAt(offsets, Math.max(0, top - buffer));
  const end = Math.min(offsets.length - 1, rowAt(offsets, top + height + buffer) + 1);
  return { start, end };
}

export function anchoredMappingScrollTop(
  previous: { rows: MappingRowPosition[]; offsets: number[] },
  next: { rows: MappingRowPosition[]; offsets: number[] },
  scroll: number,
) {
  if (scroll === 0 || !previous.rows.length || !next.rows.length) return 0;
  // Round into an aligned row instead of anchoring to the preceding file's gap.
  const index = rowAt(previous.offsets, scroll + 0.5);
  const anchor = previous.rows[index]!;
  const match = next.rows.findIndex(row => row.key === anchor.key || row.file === anchor.file &&
    anchor.first !== undefined && row.first !== undefined && row.end !== undefined &&
    row.first <= anchor.first && row.end > anchor.first);
  if (match >= 0) {
    const offset = Math.min(Math.max(0, scroll - previous.offsets[index]!),
      next.offsets[match + 1]! - next.offsets[match]! - 1);
    return next.offsets[match]! + offset;
  }
  const file = next.rows.findIndex(row => row.file === anchor.file);
  return file < 0 ? 0 : next.offsets[file]!;
}
