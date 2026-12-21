import assert from 'node:assert/strict';
import test from 'node:test';
import { coverageChange, coverageLabels, coverageTarget } from '../client/src/fileCoverage.ts';
import { createImportDraftStore } from '../client/src/importDraftStore.ts';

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


test('a polled Import draft change keeps unrelated row snapshots and removes absent drafts', () => {
  const store = createImportDraftStore();
  const first = { revision: 'first', draft: { title: 'Original' } };
  const second = { revision: 'second', draft: { title: 'Another series' } };
  const removed = { revision: 'removed', draft: {} };
  const updated = { revision: 'updated', draft: { title: 'Remote edit' } };
  store.replace({ a: first, b: second, c: removed });
  const original = store.getSnapshot();
  let updates = 0;
  const unsubscribe = store.subscribe(() => updates++);

  store.replace(structuredClone(original));
  assert.equal(store.getSnapshot(), original);
  assert.equal(updates, 0);

  store.replace({ a: updated, b: structuredClone(second) });
  assert.equal(store.getSnapshot().a, updated);
  assert.equal(store.getSnapshot().b, second);
  assert.equal(store.getSnapshot().c, undefined);
  assert.equal(original.a, first);
  assert.equal(updates, 1);

  unsubscribe();
  store.replace({});
  assert.equal(updates, 1);
});

test('a local Import draft save and clear touch only their series', () => {
  const store = createImportDraftStore();
  const other = { revision: 'other' };
  store.replace({ b: other });
  const saved = { revision: 'acknowledged' };
  store.save('a', saved);
  const current = store.getSnapshot();
  assert.equal(current.a, saved);
  assert.equal(current.b, other);

  store.clear('absent');
  assert.equal(store.getSnapshot(), current);
  store.clear('a');
  assert.equal(store.getSnapshot().a, undefined);
  assert.equal(store.getSnapshot().b, other);
  assert.equal(current.a, saved);
});
