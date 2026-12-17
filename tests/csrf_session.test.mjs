import assert from 'node:assert/strict';
import test from 'node:test';
import { clearCsrfToken, csrfFetch, csrfSessionChanged } from '../client/src/api.ts';

const save = '/api/library/series/metadata';
const options = { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: '{"title":"Fixture"}' };
const empty = () => new Response(null, { status: 204 });
const header = request => request.headers.get('X-CSRF-Token');

test('concurrent and sequential saves share one token request', async t => {
  clearCsrfToken();
  const challenge = Promise.withResolvers();
  const fetch = t.mock.method(globalThis, 'fetch', async url => url === '/api/csrf' ? challenge.promise : empty());
  const first = csrfFetch(save, options);
  const second = csrfFetch(save, options);
  assert.deepEqual(fetch.mock.calls.map(call => call.arguments[0]), ['/api/csrf']);
  challenge.resolve(Response.json({ token: 'session-token' }));
  await Promise.all([first, second]);
  await csrfFetch(save, options);
  const writes = fetch.mock.calls.slice(1);
  assert.equal(writes.length, 3);
  for (const { arguments: [url, request] } of writes) {
    assert.equal(url, save);
    assert.equal(header(request), 'session-token');
    assert.equal(request.headers.get('Content-Type'), 'application/json');
    assert.equal(request.body, options.body);
    assert.equal(request.mode, 'same-origin');
  }
});

test('an auth transition discards an outstanding token before it can authorize a save', async t => {
  clearCsrfToken();
  const old = Promise.withResolvers();
  let challenges = 0;
  const fetch = t.mock.method(globalThis, 'fetch', async url => {
    if (url !== '/api/csrf') return empty();
    return ++challenges === 1 ? old.promise : Response.json({ token: 'current' });
  });
  const preTransition = csrfFetch(save, options);
  csrfSessionChanged();
  await csrfFetch(save, options);
  old.resolve(Response.json({ token: 'previous' }));
  await assert.rejects(preTransition, /session changed/);
  await csrfFetch(save, options);
  assert.equal(challenges, 2);
  assert.deepEqual(fetch.mock.calls.filter(call => call.arguments[0] === save).map(call => header(call.arguments[1])),
    ['current', 'current']);
});

test('a validation or auth response returns once and refreshes the next explicit save', async t => {
  let challenges = 0;
  let writes = 0;
  let failure;
  const fetch = t.mock.method(globalThis, 'fetch', async url => {
    if (url === '/api/csrf') return Response.json({ token: `token-${++challenges}` });
    writes++;
    return failure ?? empty();
  });
  for (const status of [400, 401, 403]) {
    clearCsrfToken();
    failure = Response.json({ message: 'Original error' }, { status });
    const before = writes;
    assert.equal(await csrfFetch(save, options), failure);
    assert.equal(writes, before + 1);
    const rejectedToken = header(fetch.mock.calls.at(-1).arguments[1]);
    failure = undefined;
    assert.equal((await csrfFetch(save, options)).status, 204);
    assert.equal(writes, before + 2);
    assert.notEqual(header(fetch.mock.calls.at(-1).arguments[1]), rejectedToken);
  }
});

test('a failed challenge can be fetched again and an aborted caller sends no mutation', async t => {
  clearCsrfToken();
  let challenges = 0;
  const challenge = Promise.withResolvers();
  const fetch = t.mock.method(globalThis, 'fetch', async url => {
    if (url !== '/api/csrf') return empty();
    return ++challenges === 1 ? new Response(null, { status: 503 }) : challenge.promise;
  });
  await assert.rejects(csrfFetch(save, options), /Could not reach the server/);
  const controller = new AbortController();
  const aborted = csrfFetch(save, { ...options, signal: controller.signal });
  const active = csrfFetch(save, options);
  controller.abort();
  challenge.resolve(Response.json({ token: 'new-token' }));
  await assert.rejects(aborted, { name: 'AbortError' });
  await active;
  assert.deepEqual(fetch.mock.calls.map(call => call.arguments[0]), ['/api/csrf', '/api/csrf', save]);
});
