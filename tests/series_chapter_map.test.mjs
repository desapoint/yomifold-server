import assert from 'node:assert/strict';
import test from 'node:test';
import { buildChapterMap } from '../client/src/seriesChapterMap.ts';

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
  assert.deepEqual(matches.get('one'), { labels: { volume: '2', chapters: ['3'] }, pageCounts: [21] });
  assert.deepEqual(matches.get('range'), { labels: { volume: '2', chapters: ['3', '4'] }, pageCounts: [44] });
  assert.deepEqual(matches.get('short'), { labels: { volume: '2', chapters: ['4'] }, pageCounts: [23], conflict: 'Page counts differ.' });
  assert.deepEqual(matches.get('volume'), { labels: { volume: '2', chapters: [] }, pageCounts: [44] });
});

test('flags ambiguous source mappings and identical files with different labels', () => {
  const { matches } = buildChapterMap([reference('3', '2', 21), reference('3', '4', 21), reference('4', '4', null)],
    [file('ambiguous', ['3'], 21), file('a', ['4'], 21, null, 'copy'), file('b', ['5'], 21, null, 'copy')]);
  assert.match(matches.get('ambiguous').conflict, /single matching volume/);
  assert.match(matches.get('a').conflict, /different numbering evidence/);
  assert.equal(matches.has('b'), false);
});
