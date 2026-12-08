import assert from 'node:assert/strict';
import test from 'node:test';
import { installProviderPresentation, listingUrl, providerHasFeature, providerLabel } from '../client/src/providerPresentation.ts';

test('presentation is supplied by the current server and does not require a hardcoded provider list', () => {
  installProviderPresentation([
    { id: 'new-provider', label: 'New provider', listingUrlTemplate: 'https://example.test/series/{id}', features: ['id-lookup'] },
    { id: 'bookwalker', label: 'BookWalker', listingUrlTemplate: 'https://bookwalker.jp/series/{id}/',
      alternateIdPrefix: 'de', alternateListingUrlTemplate: 'https://bookwalker.jp/{id}/' },
    { id: 'gallery', label: 'Gallery', features: ['gallery-url-lookup'] },
  ]);
  assert.equal(providerLabel('new-provider'), 'New provider');
  assert.equal(providerLabel('legacy'), 'Source unknown');
  assert.equal(providerLabel('unknown'), 'unknown');
  assert.equal(providerHasFeature('gallery', 'gallery-url-lookup'), true);
  assert.equal(providerHasFeature('gallery', 'id-lookup'), false);
  assert.equal(listingUrl({ provider: 'new-provider', id: 'a/b?c' }), 'https://example.test/series/a%2Fb%3Fc');
  assert.equal(listingUrl({ provider: 'bookwalker', id: 'de123' }), 'https://bookwalker.jp/de123/');
  assert.equal(listingUrl({ provider: 'bookwalker', id: '123' }), 'https://bookwalker.jp/series/123/');
  assert.equal(listingUrl({ provider: 'other', id: 'https://example.test/work' }), 'https://example.test/work');
  assert.equal(listingUrl({ provider: 'other', id: 'http://example.test/work' }), undefined);
  assert.equal(listingUrl({ provider: 'other', id: 'https://user:pass@example.test/work' }), undefined);
  assert.equal(listingUrl({ provider: 'new-provider', id: 'javascript:alert(1)' }), undefined);
  installProviderPresentation([]);
  assert.equal(providerLabel('new-provider'), 'new-provider');
  assert.equal(listingUrl({ provider: 'new-provider', id: '123' }), undefined);
});
