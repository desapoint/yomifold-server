// Exercise the actual TSX components with the existing Vite/React dependencies.
// Produce an inspectable, self-contained HTML fixture from the rendered markup.
// This checks presentation semantics, not browser interaction or accessibility as a whole.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { readdir, readFile, writeFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const client = fileURLToPath(new URL('../client/', import.meta.url));
const require = createRequire(new URL('../client/package.json', import.meta.url));
const React = require('react');
const { renderToStaticMarkup } = require('react-dom/server');
const { createServer } = await import(pathToFileURL(require.resolve('vite')).href);
const vite = await createServer({ root: client, configFile: false, appType: 'custom',
  server: { middlewareMode: true, hmr: false, watch: null } });
const noop = () => {};
try {
  const { ReaderFinishTile } = await vite.ssrLoadModule('/src/ReaderFinishTile.tsx');
  const { LibraryCoverFrame } = await vite.ssrLoadModule('/src/LibraryCoverSettings.tsx');
  const { SeriesStructureOverview } = await vite.ssrLoadModule('/src/SeriesStructureOverview.tsx');
  const e = React.createElement;
  const render = renderToStaticMarkup;
  const next = { contentId: 'synthetic', fileId: 'synthetic', rootId: 'synthetic', seriesKey: 'synthetic',
    volume: null, chapter: '7', volumeArchive: false };
  const empty = { next: null, gap: false, missingChapters: [], missingVolumes: [], coverageUnknown: true };
  const tile = ending => render(e(ReaderFinishTile, { ending, failed: false, kind: 'Chapter',
    tracked: true, completed: true, blocked: false, rtl: true, onNext: noop, onMark: noop, onRetry: noop }));
  const possible = tile({ ...empty, next, gap: true, coverageUnknown: false, possibleChapterGaps: [{ first: 3, last: 3 }] });
  assert.match(possible, /Possible numeric gap · Chapter 3 \(publication not confirmed\)/);
  assert.doesNotMatch(possible, /Known missing locally/);
  const decimal = tile({ ...empty, next, gap: true, coverageUnknown: false,
    missingChapterLabels: [{ volume: null, chapter: '6.5', chapterId: 'decimal' }] });
  assert.match(decimal, /Known missing locally · Chapter 6\.5/);
  assert.match(decimal, /Skip to chapter 7/);
  assert.doesNotMatch(decimal, /Possible numeric gap/);
  const named = tile({ ...empty, missingChapterLabels: [{ volume: '1', chapter: 'Extra: Afterword', chapterId: 'extra' }] });
  assert.match(named, /Known missing locally · Chapter Vol\. 1 · Extra: Afterword/);
  const unplaced = tile({ ...empty, unplacedMissingChapterLabels: [{ volume: null, chapter: 'Extra: Omake', chapterId: 'unplaced' }] });
  assert.match(unplaced, /Known missing labels without a confirmed reading position · Extra: Omake/);
  assert.doesNotMatch(unplaced, /Known missing locally/);
  const terminal = tile(empty);
  assert.match(terminal, /Release coverage is unknown/);
  assert.doesNotMatch(terminal, /Chapter 8|Known missing locally|Possible numeric gap/);
  const cover = render(e(LibraryCoverFrame, {
    reading: { status: 'waiting', unit: 'chapters', scope: 'identified-chapters', read: 8, total: 8 },
    children: e('div', { className: 'grid h-40 place-items-center bg-inset' }, 'Synthetic cover'),
  }));
  assert.match(cover, /aria-valuetext="8\/8 identified chapters"/);
  assert.match(cover, /aria-label="Waiting · known\/local progress complete"/);
  const fileCover = render(e(LibraryCoverFrame, {
    reading: { status: 'completed', unit: null, scope: 'local-files', read: 1, total: 1 },
    children: e('div', { className: 'grid h-40 place-items-center bg-inset' }, 'Synthetic unnumbered file'),
  }));
  assert.match(fileCover, /aria-valuetext="1\/1 file"/);
  const overview = render(e(SeriesStructureOverview, {
    structure: { volumes: [], unassignedFiles: new Set(), unassignedChapters: [], knownChapterLabels: 0 },
    details: { metadata: { totalChapters: 8, totalVolumes: null }, chapterSummary: {
      identifiedChapterCount: 7, knownMissingChapterCount: 0, unavailableChapterCount: 1,
      unresolvedChapterCount: 2, declaredChapterCount: 1, historicalReadCount: 3,
    } },
    files: [], onFiles: noop, onEditions: noop, onAssignments: noop,
  }));
  assert.match(overview, /Identified chapters/);
  assert.match(overview, /8 reported · scope unknown/);
  assert.match(overview, /0 known missing · 1 unavailable · 2 unresolved · 1 user-declared · 3 historical reads/);
  assert.match(overview, /Reported chapter totals do not establish a final chapter number/);
  const styles = await readdir(resolve(client, 'dist/assets'));
  const css = (await Promise.all(styles.filter(name => name.endsWith('.css'))
    .map(name => readFile(resolve(client, 'dist/assets', name), 'utf8')))).join('\n');
  const section = (title, markup) => '<section><h2 class="text-lg font-semibold mb-3">' + title + '</h2>' + markup + '</section>';
  const html = '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">' +
    '<title>T01B presentation evidence</title><style>' + css + '</style></head><body class="bg-canvas text-ink">' +
    '<main class="mx-auto grid max-w-6xl gap-6 p-6"><h1 class="text-2xl font-semibold">T01B rendered component fixtures</h1>' +
    section('Reported versus identified', overview) +
    '<div class="grid grid-cols-2 gap-6">' + section('Possible gap', possible) + section('Confirmed fractional gap', decimal) +
    section('Ordered named extra', named) + section('Unplaced extra', unplaced) + section('Unknown terminal', terminal) +
    section('Scoped progress', cover + fileCover) + '</div></main></body></html>';
  await writeFile(process.argv[2] ?? 't01b-ui.html', html, 'utf8');
  console.log('T01B rendered UI fixture assertions passed');
} finally {
  await vite.close();
}
