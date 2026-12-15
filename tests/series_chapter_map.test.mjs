import assert from 'node:assert/strict';
import test from 'node:test';
import { chapterCoverage, volumeCoverage } from '../client/src/duplicateCoverage.ts';
import { comparePublicationLabels } from '../client/src/publicationLabelOrder.ts';
import { planPageInsertion, planPageRenumbering } from '../client/src/pageReviewNumbering.ts';
import { buildSeriesStructure } from '../client/src/seriesStructure.ts';
import { canPreviewChapters, chapterRange } from '../client/src/provisionalChapters.ts';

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
