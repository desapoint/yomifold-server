import assert from 'node:assert/strict';
import test from 'node:test';
import { monitorConnection } from '../client/src/connectionMonitor.ts';

function mockBrowser(t) {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const window = Object.assign(new EventTarget(), {
    setTimeout: (...args) => setTimeout(...args),
    clearTimeout: (...args) => clearTimeout(...args),
  });
  const document = Object.assign(new EventTarget(), { visibilityState: 'visible' });
  Object.assign(globalThis, { window, document });
  let stop;
  t.after(() => {
    stop?.();
    delete globalThis.window;
    delete globalThis.document;
  });
  return {
    window,
    start(...args) {
      stop = monitorConnection(...args);
    },
    changeVisibility(visibilityState) {
      document.visibilityState = visibilityState;
      document.dispatchEvent(new Event('visibilitychange'));
    },
  };
}

async function advance(t, milliseconds) {
  t.mock.timers.tick(milliseconds);
  await Promise.resolve();
  await Promise.resolve();
}

test('healthy tabs keep the visible cadence and slow down while hidden', async t => {
  const browser = mockBrowser(t);
  const results = [];
  browser.start(async () => true, status => results.push(status));

  await advance(t, 0);
  assert.deepEqual(results, [true]);
  await advance(t, 4_999);
  assert.equal(results.length, 1);
  await advance(t, 1);
  assert.equal(results.length, 2);
  browser.changeVisibility('hidden');
  await advance(t, 29_999);
  assert.equal(results.length, 2);
  await advance(t, 1);
  assert.equal(results.length, 3);
  browser.changeVisibility('visible');
  await advance(t, 0);
  assert.equal(results.length, 4);
});

test('failed probes retry sooner and the online event checks immediately', async t => {
  const browser = mockBrowser(t);
  const attempts = [];
  const results = [];
  let online = false;
  browser.start(async (_signal, reconnecting) => {
    attempts.push(reconnecting);
    return online;
  }, status => results.push(status));

  await advance(t, 0);
  await advance(t, 1_999);
  assert.deepEqual(results, [false]);
  await advance(t, 1);
  assert.deepEqual(results, [false, false]);
  browser.changeVisibility('hidden');
  await advance(t, 9_999);
  assert.equal(attempts.length, 2);
  await advance(t, 1);
  assert.equal(attempts.length, 3);
  online = true;
  browser.window.dispatchEvent(new Event('online'));
  await advance(t, 0);
  assert.deepEqual(attempts, [false, true, true, true]);
  assert.deepEqual(results, [false, false, false, true]);
  await advance(t, 29_999);
  assert.equal(attempts.length, 4);
});

test('returning to a visible tab replaces a stalled probe and ignores its late result', async t => {
  const browser = mockBrowser(t);
  const pending = Promise.withResolvers();
  const attempts = [];
  const results = [];
  browser.start(signal => {
    attempts.push(signal);
    return attempts.length === 1 ? pending.promise : Promise.resolve(true);
  }, status => results.push(status));

  browser.changeVisibility('hidden');
  browser.changeVisibility('visible');
  assert.equal(attempts.length, 2);
  assert.equal(attempts[0].aborted, true);
  pending.resolve(false);
  await advance(t, 0);
  assert.deepEqual(results, [true]);
});
