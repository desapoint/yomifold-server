import assert from 'node:assert/strict';
import test from 'node:test';
import { chapterCoverage, volumeCoverage } from '../client/src/duplicateCoverage.ts';
import { comparePublicationLabels } from '../client/src/publicationLabelOrder.ts';
import { buildSeriesStructure } from '../client/src/seriesStructure.ts';
import { canPreviewChapters, chapterRange, provisionalChapterPage } from '../client/src/provisionalChapters.ts';

const structure = (options = {}) => buildSeriesStructure({ reviewed: [], editions: [], files: [], indexedVolumes: [], totalVolumes: null, ...options });
const file = (id, chapters, volume = null, multipleVolumes = false) => ({
  id, contentId: id, relativePath: id + '.cbz', pageCount: 100, coverage: { volume, chapters, multipleVolumes },
});

test('reported volumes appear even without files, without inventing chapter labels', () => {
  const result = structure({ totalVolumes: 4 });
  assert.deepEqual(result.volumes.map(item => item.volume), ['1', '2', '3', '4']);
  assert.equal(result.knownChapterLabels, 0);
  assert.deepEqual([...result.volumes[3].sources], ['Reported volume total']);
  assert.equal(result.volumes[3].files.size, 0);
});

test('72 reported chapters with 13 volume-only files produce a separate two-page preview', () => {
  const files = Array.from({ length: 13 }, (_, index) => file(`volume-${index + 1}`, [], String(index + 1)));
  const result = structure({ files });
  assert.deepEqual(provisionalChapterPage(72, 0), { page: 0, pageCount: 2, first: 1, last: 48 });
  assert.deepEqual(provisionalChapterPage(72, 1), { page: 1, pageCount: 2, first: 49, last: 72 });
  assert.equal(result.volumes.length, 13);
  assert.equal(result.knownChapterLabels, 0);
  assert.ok(result.volumes.every(volume => volume.chapters.length === 0));
});

test('a numbering preview leaves zero, decimal and named chapter identities intact', () => {
  const files = [file('mapped', ['0', '6', '6.5', 'Extra: Afterword'], '1')];
  assert.equal(provisionalChapterPage(8, 0).last, 8);
  assert.deepEqual(structure({ files }).volumes[0].chapters.map(row => row.label), ['0', '6', '6.5', 'Extra: Afterword']);
});

test('changing the reported total clamps the preview and large totals stay bounded', () => {
  assert.deepEqual(provisionalChapterPage(10, 9), { page: 0, pageCount: 1, first: 1, last: 10 });
  for (const total of [null, 0, -1, 2.5, NaN, Infinity]) {
    assert.equal(canPreviewChapters(total), false);
    assert.equal(provisionalChapterPage(total, 0), null);
  }
  const last = provisionalChapterPage(2_147_483_647, Number.MAX_SAFE_INTEGER);
  assert.equal(last.page, last.pageCount - 1);
  assert.equal(last.last, 2_147_483_647);
  assert.ok(last.last - last.first + 1 <= 48);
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
