import assert from 'node:assert/strict';
import test from 'node:test';
import { chapterCoverage, volumeCoverage } from '../client/src/duplicateCoverage.ts';
import { comparePublicationLabels } from '../client/src/publicationLabelOrder.ts';
import { planPageInsertion, planPageRenumbering } from '../client/src/pageReviewNumbering.ts';
import { buildSeriesStructure } from '../client/src/seriesStructure.ts';
import { canPreviewChapters, chapterRange } from '../client/src/provisionalChapters.ts';
import { anchoredMappingScrollTop, mappingRowWindow, previewRows } from '../client/src/mappingPreviewRows.ts';
import { releaseLayoutHasChanges } from '../client/src/releaseLayoutChanges.ts';

const structure = (options = {}) => buildSeriesStructure({ reviewed: [], editions: [], files: [], indexedVolumes: [], totalVolumes: null, ...options });
const file = (id, chapters, volume = null, multipleVolumes = false) => ({
  id, contentId: id, relativePath: id + '.cbz', pageCount: 100, coverage: { volume, chapters, multipleVolumes },
});

const starts = (file, labels) => labels.map((chapter, index) => ({ file, index, chapter }));
const renamed = result => result.changes.map(({ chapter, label }) => [chapter, label]);

test('renaming a prologue shifts later reviewed chapters and decimal suffixes across files', () => {
  const chapters = [...starts('a', ['0', '0.05', '1']), ...starts('b', ['1.5', '2', '4'])];
  assert.match(planPageRenumbering(chapters, 0, '1', false).error, /already exists/);
  assert.deepEqual(renamed(planPageRenumbering(chapters, 0, '1', true)),
    [['0', '1'], ['0.05', '1.05'], ['1', '2'], ['1.5', '2.5'], ['2', '3'], ['4', '5']]);
});

test('renaming to a decimal can shift whole numbers down while keeping intervening decimals ordered', () => {
  const chapters = starts('a', ['6', '7', '7.25', '7.5', '8', '8.5', '9']);
  assert.deepEqual(renamed(planPageRenumbering(chapters, 1, '6.5', false)), [['7', '6.5']]);
  assert.deepEqual(renamed(planPageRenumbering(chapters, 1, '6.5', true)),
    [['7', '6.5'], ['7.25', '6.625'], ['7.5', '6.75'], ['8', '7'], ['8.5', '7.5'], ['9', '8']]);
});

test('renumbering stops at a file that restarts numbering and rejects unrepresentable numbers', () => {
  const chapters = [...starts('a', ['0', '1']), ...starts('b', ['2', '3']), ...starts('c', ['1', '2'])];
  const plan = planPageRenumbering(chapters, 0, '1', true);
  assert.equal(plan.restart, true);
  assert.deepEqual(renamed(plan), [['0', '1'], ['1', '2'], ['2', '3'], ['3', '4']]);
  assert.match(planPageRenumbering(starts('a', ['0', '1']), 0, '999999', true).error, /do not fit/);
  assert.match(planPageRenumbering(starts('a', ['6', '7', '7.5', '8']), 1, '6.999999', true).error, /do not fit/);
});

test('inserting a chapter offers a custom number or an explicit shift across files', () => {
  const chapters = [...starts('a', ['3']), ...starts('b', ['4', '4.5']), ...starts('c', ['5']), ...starts('d', ['1', '2'])];
  assert.match(planPageInsertion(chapters, 1, '4', false).error, /before Chapter 4/);
  assert.deepEqual(renamed(planPageInsertion(chapters, 1, '3.5', false)), []);
  const shift = planPageInsertion(chapters, 1, '4', true);
  assert.equal(shift.restart, true);
  assert.deepEqual(renamed(shift), [['4', '5'], ['4.5', '5.5'], ['5', '6']]);
});

test('reported volumes appear even without files, without inventing chapter labels', () => {
  const result = structure({ totalVolumes: 4 });
  assert.deepEqual(result.volumes.map(item => item.volume), ['1', '2', '3', '4']);
  assert.equal(result.knownChapterLabels, 0);
  assert.deepEqual([...result.volumes[3].sources], ['Reported volume total']);
  assert.equal(result.volumes[3].files.size, 0);
});

test('volume-only coverage preserves the distinction between reported counts and known chapters', () => {
  const files = Array.from({ length: 13 }, (_, index) => file(`volume-${index + 1}`, [], String(index + 1)));
  const result = structure({ files });
  assert.equal(canPreviewChapters(72), true);
  assert.equal(result.volumes.length, 13);
  assert.equal(result.knownChapterLabels, 0);
  assert.ok(result.volumes.every(volume => volume.chapters.length === 0));
});

test('catalog page review contributes chapter zero without changing the file coverage', () => {
  const files = [file('mapped', ['6', '6.5', 'Extra: Afterword'], '1')];
  const result = structure({ files, catalogChapters: [{ chapter: '0', contentId: 'mapped', volume: '1' }] });
  assert.deepEqual(result.volumes[0].chapters.map(row => row.label), ['0', '6', '6.5', 'Extra: Afterword']);
  assert.deepEqual([...result.volumes[0].chapters[0].files], ['mapped']);
  assert.deepEqual(files[0].coverage.chapters, ['6', '6.5', 'Extra: Afterword']);
});

test('reported counts must be positive integers', () => {
  for (const total of [null, 0, -1, 2.5, NaN, Infinity]) assert.equal(canPreviewChapters(total), false);
  assert.equal(canPreviewChapters(2_147_483_647), true);
});

test('reviewers can enter a complete or partial numbered range in one edit', () => {
  assert.deepEqual(chapterRange('1', '125', 125, 500), { first: 1, last: 125, length: 125 });
  assert.deepEqual(chapterRange('008', '13', 125, 500), { first: 8, last: 13, length: 6 });
  for (const [first, last] of [['0', '10'], ['10', '9'], ['1', '126'], ['1', ''], ['1.5', '7'], ['1e0', '7']])
    assert.equal(chapterRange(first, last, 125, 500), null);
  assert.equal(chapterRange('1', '501', 1_000, 500), null);
});

test('explicit chapter label count preserves zero, decimals and extras', () => {
  const result = structure({ files: [file('a', ['0', '1', '01.0', '1.5', 'Extra: Afterword', '56'], '1')] });
  assert.equal(result.knownChapterLabels, 5);
  assert.deepEqual(result.volumes[0].chapters.map(chapter => chapter.label), ['0', '1', '1.5', '56', 'Extra: Afterword']);
});

test('local conflicts remain unresolved until reviewed', () => {
  const files = [file('a', ['4.5'], '1'), file('b', ['4.5'], '2')];
  assert.deepEqual(structure({ files }).unassignedChapters[0].volumeOptions, ['1', '2']);
  const reviewed = structure({ files, reviewed: [{ chapter: '4.5', volume: '2' }] });
  assert.equal(reviewed.volumes[1].chapters[0].label, '4.5');
  assert.equal(reviewed.unassignedChapters.length, 0);
});

test('manual membership and edition manifests exist without files', () => {
  const result = structure({ reviewed: [{ chapter: '3.5', volume: '2' }],
    editions: [{ id: 'absolute', edition: 'Original', volume: '3', chapters: ['4', '5'], contentIds: [], absoluteNumbering: true },
      { id: 'reset', edition: 'Renumbered', volume: '4', chapters: ['1', '2'], contentIds: [], absoluteNumbering: false }] });
  assert.equal(result.knownChapterLabels, 3);
  assert.deepEqual(result.volumes[1].chapters.map(chapter => chapter.label), ['4', '5']);
  assert.deepEqual(result.volumes[2].editions[0].chapters, ['1', '2']);
});

test('volume-only archives, collections, and unknown files retain distinct coverage', () => {
  const result = structure({ files: [file('volume', [], '1'), file('collection', ['1:3', '2:4.5'], null, true), file('unknown', [])] });
  assert.equal(result.knownChapterLabels, 2);
  assert.deepEqual([...result.volumes[0].files].sort(), ['collection', 'volume']);
  assert.equal(result.volumes[1].chapters[0].label, '4.5');
  assert.deepEqual([...result.unassignedFiles], ['unknown']);
});

test('exact decimal and part order agrees across structure and duplicate displays', () => {
  const labels = ['Extra: Afterword', '7.1 Part 10', '7b', '6.5', '7.025', '7#1', '6.1', '7.1 Part 2', '7a', '6.05', '0', '7'];
  const ordered = ['0', '6.05', '6.1', '6.5', '7', '7#1', '7a', '7b', '7.025', '7.1 Part 2', '7.1 Part 10', 'Extra: Afterword'];
  assert.deepEqual([...labels].sort(comparePublicationLabels), ordered);
  const result = structure({ files: [file('a', labels, '1')] });
  assert.equal(result.knownChapterLabels, labels.length);
  assert.deepEqual(result.volumes[0].chapters.map(chapter => chapter.label), ordered);
  const expected = labels.map(chapter => ({ volume: '1', chapter }));
  assert.deepEqual(chapterCoverage([], expected).map(row => row.chapter), ordered);
  assert.deepEqual(volumeCoverage([], ['6.5', '6.05', '6.1', '7'].map(volume => ({ volume, chapter: '1' }))).map(row => row.volume),
    ['6.05', '6.1', '6.5', '7']);
});

test('preview rows split around nested folder headings and keep distinct file ranges', () => {
    const parent = { id: '3-0', name: 'Folder', first: 3, last: 6, children: [] };
    const child = { id: '3-1', name: 'Child', first: 3, last: 4, children: [] };
    parent.children = [child];
    const { rows, fileRanges } = previewRows([{ id: 'a' }, { id: 'b' }],
        { a: { paths: Array.from({ length: 7 }, (_, index) => `p${index}.jpg`) } },
        { a: { starts: new Map([[3, [parent, child]]]) } }, 2, 440, 16);
    assert.deepEqual(rows.map(row => row.kind === 'pages' ? [row.first, row.end] : row.key),
        ['a', [0, 2], [2, 3], 'a:folder:3-0', 'a:folder:3-1', [3, 5], [5, 7], 'b', 'b:loading']);
    assert.deepEqual([...fileRanges], [['a', { start: 0, end: 7 }], ['b', { start: 7, end: 9 }]]);
});

test('preview window remains bounded anywhere in a long combined release', () => {
    const offsets = Array.from({ length: 10001 }, (_, index) => index * 250);
    for (const top of [0, 250, 1250000, 2499250]) {
        const { start, end } = mappingRowWindow(offsets, top, 750);
        assert.ok(start <= top / 250 && end >= top / 250 + 3);
        assert.ok(end - start <= 8);
    }
    assert.deepEqual(mappingRowWindow([0], 0, 750), { start: 0, end: 0 });
});

test('a jump remains anchored to its file when archives above it finish loading', () => {
    const first = { key: 'a', file: 'a' };
    const last = { key: 'b', file: 'b' };
    const previous = { rows: [first, { key: 'a:loading', file: 'a' }, last], offsets: [0, 64, 300, 364] };
    const next = { rows: [first, { key: 'a:pages:0-4', file: 'a', first: 0, end: 4 }, last],
        offsets: [0, 64, 420, 484] };
    assert.equal(anchoredMappingScrollTop(previous, next, 300), 420);
    assert.equal(anchoredMappingScrollTop(previous, next, 299.75), 420);
});

test('the anchor follows the same page when a narrower grid repartitions the rows', () => {
    const header = { key: 'a', file: 'a' };
    const previous = {
        rows: [header, { key: 'a:pages:4-8', file: 'a', first: 4, end: 8 }],
        offsets: [0, 64, 360],
    };
    const next = {
        rows: [header, { key: 'a:pages:3-6', file: 'a', first: 3, end: 6 }],
        offsets: [0, 70, 400],
    };
    assert.equal(anchoredMappingScrollTop(previous, next, 80), 86);
});


test('release draft comparisons reuse snapshots and respect a new saved baseline', () => {
  let serialized = 0;
  function snapshot(items) {
    return { name: 'Default', items, toJSON() {
      serialized++;
      return { name: this.name, items: this.items };
    } };
  }
  const saved = snapshot(['first', 'second']);
  const edited = snapshot(['second', 'first']);
  const equivalent = snapshot(['first', 'second']);

  assert.equal(releaseLayoutHasChanges(saved, null), true);
  assert.equal(releaseLayoutHasChanges(saved, saved), false);
  assert.equal(serialized, 0);
  assert.equal(releaseLayoutHasChanges(edited, saved), true);
  assert.equal(releaseLayoutHasChanges(equivalent, saved), false);
  assert.equal(serialized, 3);

  // Undo and redo can reuse the same snapshot objects. A save changes the baseline.
  assert.equal(releaseLayoutHasChanges(equivalent, saved), false);
  assert.equal(releaseLayoutHasChanges(edited, saved), true);
  assert.equal(serialized, 3);
  assert.equal(releaseLayoutHasChanges(edited, edited), false);
  assert.equal(releaseLayoutHasChanges(equivalent, edited), true);
  assert.equal(serialized, 5);
});
