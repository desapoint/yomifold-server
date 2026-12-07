import assert from 'node:assert/strict';
import test from 'node:test';
import { allowedMatch, buildChapterMap, buildSeriesStructure, mangaDexListedRange, matchOverrideChapters, seriesChapterRanges } from '../client/src/seriesChapterMap.ts';

const reference = (chapter, volume, pageCount) => ({ chapter, volume, pageCount });
const file = (id, chapters, pageCount, volume = null, contentId = id) => ({
  id, contentId, relativePath: `${id}.cbz`, pageCount, coverage: { volume, chapters },
});

test('loads a volume map without local files and collapses identical provider references', () => {
  const { rows } = buildChapterMap([reference('03', '02', 21), reference('3.0', '2', 22)], []);
  assert.equal(rows.length, 1);
  assert.equal(rows[0].chapter, '3');
  assert.equal(rows[0].volume, '2');
  assert.deepEqual([...rows[0].pageCounts], [21, 22]);
  assert.equal(rows[0].files.size, 0);
});

test('checks chapter and volume page counts without claiming chapter coverage for a volume file', () => {
  const { matches } = buildChapterMap([reference('3', '2', 21), reference('4', '2', 23)],
    [file('one', ['3'], 21), file('range', ['3', '4'], 44), file('short', ['4'], 11), file('volume', [], 44, '2')]);
  assert.deepEqual(matches.get('one'), { labels: { volume: '2', chapters: ['3'] }, pageCounts: [21], mismatches: [] });
  assert.deepEqual(matches.get('range'), { labels: { volume: '2', chapters: ['3', '4'] }, pageCounts: [44], mismatches: [] });
  assert.deepEqual(matches.get('short'), { labels: { volume: '2', chapters: ['4'] }, pageCounts: [23], mismatches: ['pages'] });
  assert.equal(allowedMatch(matches.get('short'), new Set(), ''), null);
  assert.deepEqual(allowedMatch(matches.get('short'), new Set(['pages']), ''), { volume: '2', chapters: ['4'] });
  assert.deepEqual(matches.get('volume'), { labels: { volume: '2', chapters: [] }, pageCounts: [44], mismatches: [], listedChapters: ['3', '4'] });
});

test('flags ambiguous source mappings and identical files with different labels', () => {
  const { matches } = buildChapterMap([reference('3', '2', 21), reference('3', '4', 21), reference('4', '4', null)],
    [file('ambiguous', ['3'], 21), file('a', ['4'], 21, null, 'copy'), file('b', ['5'], 21, null, 'copy')]);
  assert.deepEqual(matches.get('ambiguous').mismatches, ['ambiguous']);
  assert.equal(allowedMatch(matches.get('ambiguous'), new Set(['ambiguous']), ''), null);
  assert.deepEqual(allowedMatch(matches.get('ambiguous'), new Set(['ambiguous']), '4'), { volume: '4', chapters: ['3'] });
  assert.deepEqual(matches.get('a').mismatches, ['copies']);
  assert.equal(matches.has('b'), false);
});

test('requires a separate override for existing saved coverage', () => {
  const saved = file('saved', ['3'], 21, '8');
  saved.coverage.reviewed = true;
  saved.coverage.evidence = { chapters: ['3'], volume: null };
  const match = buildChapterMap([reference('3', '2', 21)], [saved]).matches.get('saved');
  assert.deepEqual(match.mismatches, ['saved']);
  assert.deepEqual(match.labels, { chapters: ['3'], volume: '2' });
  assert.equal(allowedMatch(match, new Set(['pages']), ''), null);
  assert.deepEqual(allowedMatch(match, new Set(['saved']), ''), match.labels);
});

test('requires the corresponding override for missing chapters, conflicting volumes, and multi-volume ranges', () => {
  const { matches } = buildChapterMap([reference('3', '2', 21), reference('4', '3', 22)],
    [file('missing', ['3', '5'], null), file('volume', ['3'], 21, '5'), file('range', ['3', '4'], 43)]);
  assert.deepEqual(allowedMatch(matches.get('missing'), new Set(['missing']), ''), { volume: '2', chapters: ['3', '5'] });
  assert.deepEqual(allowedMatch(matches.get('volume'), new Set(['volume']), ''), { volume: '2', chapters: ['3'] });
  assert.deepEqual(allowedMatch(matches.get('range'), new Set(['multiple']), ''), { volume: null, chapters: ['2:3', '3:4'] });
});

test('builds one series map across versions and preserves a manual volume override', async () => {
  const { mangaDexVolumeEntries, effectiveChapterVolumes, inheritedFileVolume } = await import('../client/src/seriesChapterMap.ts');
  const entries = mangaDexVolumeEntries([
    reference('01', '2', 15), reference('1', '2', 19),
    reference('2', '2', 16), reference('2', '3', 16),
  ]);
  assert.deepEqual(entries, [{ chapter: '1', volume: '2' }]);
  const effective = effectiveChapterVolumes(entries, [{ chapter: '1', volume: '4' }]);
  assert.equal(inheritedFileVolume({ volume: null, chapters: ['1'] }, effective), '4');
  assert.equal(inheritedFileVolume({ volume: '7', chapters: ['1'] }, effective), '7');
  assert.equal(inheritedFileVolume({ volume: null, chapters: ['1', '2'] }, effective), null);
});

test('displays only chapters assigned to the matched volume and preserves gaps and decimals', () => {
  const ranges = seriesChapterRanges(new Map([
    ['13', '2'], ['9', '2'], ['11.5', '2'], ['8', '2'], ['12', '2'],
    ['10', '2'], ['11', '3'], ['14', '3'], ['bonus', '2'],
  ]));
  assert.equal(ranges.get('2'), '8-10, 11.5, 12-13');
  assert.equal(ranges.get('3'), '11, 14');
  assert.equal(ranges.get('4'), undefined);
});

test('shows all chapters listed for a volume and requires an override when numbering conflicts', () => {
  const references = [reference('0', '1', 38), reference('0', '2', 41), reference('1', '1', 41),
    reference('1', '2', 42), reference('2.5', '1', 7)];
  const inherited = new Map([['2.5', '1']]);
  const match = buildChapterMap(references, [file('whole', [], 100, '1')], inherited).matches.get('whole');
  assert.deepEqual(match.mismatches, ['ambiguous', 'pages']);
  assert.equal(mangaDexListedRange(match), '0-1, 2.5');
  assert.equal(allowedMatch(match, new Set(['pages']), '1'), null);
  assert.ok(allowedMatch(match, new Set(['ambiguous', 'pages']), '1'));
  assert.equal(matchOverrideChapters(match, inherited), '0-1, 2.5');
});

const structure = (options = {}) => buildSeriesStructure({ references: [], saved: [], reviewed: [], files: [],
  indexedVolumes: [], totalVolumes: null, ...options });

test('series overview includes reported volumes without files or chapter data', () => {
  const result = structure({ totalVolumes: 4, references: [reference('1', '1', 20), reference('2', '1', 20)] });
  assert.deepEqual(result.volumes.map(item => item.volume), ['1', '2', '3', '4']);
  assert.equal(result.volumes[3].chapters.length, 0);
  assert.equal(result.volumes[3].files.size, 0);
  assert.deepEqual([...result.volumes[3].sources], ['Reported volume total']);
});

test('known chapter labels count distinct decimals, zero, and named extras, not a final chapter number', () => {
  const result = structure({ references: [reference('0', '1', 8), reference('1', '1', 20), reference('01.0', '1', 21),
    reference('1.5', '1', 5), reference('Extra: Afterword', '1', null), reference('56', null, 12), reference(null, '2', null)] });
  assert.equal(result.knownChapterLabels, 5);
  assert.deepEqual(result.volumes[0].chapters.map(chapter => chapter.label), ['0', '1', '1.5', 'Extra: Afterword']);
  assert.equal(result.unassignedChapters[0].label, '56');
  assert.equal(result.unnumberedListings, 1);
});

test('provider conflicts stay unresolved and manual assignments take priority', () => {
  const references = [reference('5.5', '1', 8), reference('5.5', '2', 8)];
  const conflict = structure({ references, files: [file('copy', ['5.5'], 8, '1')] });
  assert.equal(conflict.knownChapterLabels, 1);
  assert.equal(conflict.unassignedChapters[0].label, '5.5');
  assert.deepEqual(conflict.unassignedChapters[0].volumeOptions, ['1', '2']);
  assert.equal(conflict.volumes[0].conflicts.length, 1);
  const reviewed = structure({ references, reviewed: [{ chapter: '5.5', volume: '2' }] });
  assert.equal(reviewed.unassignedChapters.length, 0);
  assert.equal(reviewed.volumes[1].chapters[0].label, '5.5');
});

test('local coverage links files without manufacturing chapter membership or volume page counts', () => {
  const result = structure({ totalVolumes: 3, references: [reference('3', '1', 21)],
    files: [file('volume', [], 200, '1'), file('chapter', ['3'], 21), file('unknown', [], 20),
      file('localExtra', ['Extra: Bonus'], 5, '2')] });
  assert.deepEqual([...result.volumes[0].files].sort(), ['chapter', 'volume']);
  assert.equal(result.volumes[0].chapters.length, 1);
  assert.deepEqual([...result.volumes[0].chapters[0].files], ['chapter']);
  assert.deepEqual([...result.unassignedFiles], ['unknown']);
  assert.equal(result.volumes[1].chapters[0].label, 'Extra: Bonus');
  assert.equal(result.volumes[2].chapters.length, 0);
});

test('saved maps preserve publication labels when the live provider is unavailable', () => {
  const result = structure({ saved: [{ chapter: '4.5', volume: '2' }], files: [] });
  assert.equal(result.volumes[0].volume, '2');
  assert.equal(result.volumes[0].chapters[0].label, '4.5');
  assert.equal(result.knownChapterLabels, 1);
});
