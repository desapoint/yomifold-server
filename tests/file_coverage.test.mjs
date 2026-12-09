import assert from 'node:assert/strict';
import test from 'node:test';
import { coverageChange, coverageLabels, coverageTarget } from '../client/src/fileCoverage.ts';

test('coverage changes preserve the reviewed file identity, revision and labels', () => {
  const file = { id: 'file', contentId: 'content', seriesKey: 'series', relativePath: 'V02.cbz',
    coverage: { revision: 'revision', volume: '2', chapters: ['7', '7.5'], multipleVolumes: false } };
  const target = coverageTarget(file);
  assert.deepEqual(target, { fileId: 'file', contentId: 'content', seriesKey: 'series', revision: 'revision' });
  assert.deepEqual(coverageChange(target, coverageLabels(file.coverage)), { ...target, volume: '2', chapters: ['7, 7.5'] });
  assert.deepEqual(coverageChange(target, { volume: ' 2 ', chapters: ' 7-9, 10.5\nExtra: Afterword , 3:11 ' }),
    { ...target, volume: '2', chapters: ['7-9, 10.5', 'Extra: Afterword , 3:11'] });
  assert.deepEqual(coverageChange(target, { volume: '2', chapters: '' }), { ...target, volume: '2', chapters: [] });
  assert.deepEqual(coverageChange(target, { volume: '', chapters: '' }), { ...target, volume: '', chapters: [] });
});

test('editing requires both content identity and the reviewed coverage revision', () => {
  const file = { id: 'file', contentId: null, seriesKey: 'series', relativePath: 'V02.cbz' };
  assert.equal(coverageTarget(file), null);
  assert.equal(coverageTarget({ ...file, contentId: 'content' }), null);
});

test('qualified multi-volume chapter labels are preserved', () => {
  assert.deepEqual(coverageLabels({ volume: null, chapters: ['2:7', '3:8', 'Extra: Afterword'] }),
    { volume: '', chapters: '2:7, 3:8, Extra: Afterword' });
});

test('qualified expressions reach the shared server parser without losing comma scope', () => {
  const target = { fileId: 'file', contentId: 'content', seriesKey: 'series', revision: 'revision' };
  assert.deepEqual(coverageChange(target, { volume: '', chapters: 'Vol.1 Ch.1-3, 5 + Vol.2 Ch.6, 8.5' }),
    { ...target, volume: '', chapters: ['Vol.1 Ch.1-3, 5 + Vol.2 Ch.6, 8.5'] });
  assert.deepEqual(coverageChange(target, { volume: '', chapters: '2:7, 3:8, Extra: Afterword' }),
    { ...target, volume: '', chapters: ['2:7, 3:8, Extra: Afterword'] });
});
