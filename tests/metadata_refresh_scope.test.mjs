import assert from 'node:assert/strict';
import test from 'node:test';
import { isStaffOnlyMetadataSave } from '../client/src/metadataRefreshScope.ts';

const before = { title: 'Work', totalChapters: 6, totalVolumes: 2,
  staff: [{ name: 'A', role: 'Story' }], providerDetails: { credits: [] }, tags: [] };
const staff = [{ name: 'B', role: 'Story' }];

test('only a changed authoritative staff array allows scoped refresh', () => {
  assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff }, { staff, fieldReviews: {}, clearMetadata: false }), true);
  assert.equal(isStaffOnlyMetadataSave(null, { ...before, staff }, { staff }), false);
  assert.equal(isStaffOnlyMetadataSave(before, before, { staff }), false);
  assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff }, {}), false);
  assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff, titleVariants: [] }, { staff }), true);
  assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff, titleVariants: [{ title: 'Work', language: 'en' }] }, { staff }), false);
});

test('structural, provider, cover and uncertain changes retain the full refresh', () => {
  for (const changed of [{ title: 'Other' }, { totalChapters: 7 }, { totalVolumes: 3 }, { tags: ['new'] },
    { author: 'B' }, { providerDetails: { credits: staff } }, { unrecognizedField: true }]) {
    assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff, ...changed }, { staff }), false);
  }
  for (const payload of [{ cover: { kind: 'local' } }, { coverReview: {} }, { providerReview: 'source' },
    { providerLinks: [] }, { fieldReviews: { title: true } }, { clearMetadata: true }]) {
    assert.equal(isStaffOnlyMetadataSave(before, { ...before, staff }, { staff, ...payload }), false);
  }
});
