import { lazy, Suspense, useEffect, useRef, useState } from 'react';
import { csrfFetch } from './api';
import { MetadataResultCard } from './MetadataSearch';
import { Select } from './Select';
import type { BrowseOption } from './SourceBrowser';
import { Button } from './ui';

import type { Field } from './LibraryMetadataReview';

const Fields = lazy(() => import('./LibraryMetadataReview').then(m => ({ default: m.ExtensionFieldReview })));
type Proposal = { revision: string; fields: Field[]; hit: Result };
type Result = { title: string; selection: string; reviewable: boolean; linked: boolean;
  metadata?: { description?: string; status?: string } };
type Page = { hits: Result[]; status: string; hasNext: boolean; number: number };
const key = (s: BrowseOption) => 'extension/' + JSON.stringify([s.identity.package, s.identity.signer, s.identity.packageSha256]);

// Manual selectors stay outside combined/automatic provider searches. No lookup runs on Library render.
export function useExtensionMetadata(work: string | undefined, title: string, query: string, saved: () => void) {
  const [sources, setSources] = useState<BrowseOption[]>([]);
  const [provider, setProvider] = useState('');
  const [choice, choose] = useState('');
  const [page, show] = useState<Page>();
  const [proposal, compare] = useState<Proposal>();
  const [target, review] = useState<Result>();
  const [loading, load] = useState(false);
  const [saving, save] = useState(false);
  const [error, fail] = useState('');
  const activeRequest = useRef<AbortController | null>(null);
  useEffect(() => {
    if (!work) return;
    const controller = new AbortController();
    void fetch('/api/extensions/sources', { cache: 'no-store', signal: controller.signal }).then(async response => {
      if (!response.ok) return;
      const state: { enabled: boolean; sources: BrowseOption[] } = await response.json();
      if (state.enabled && !controller.signal.aborted)
        setSources(state.sources.filter(s => s.metadataProvider && s.modes.search && !s.isolated && !s.preview && !s.ownerSearch));
    }).catch(() => {});
    return () => { controller.abort(); activeRequest.current?.abort(); };
  }, [work]);
  const providers = [...new Map(sources.map(s => [key(s), s.name]))].map(([id, name]) =>
    ({ id, label: name + ' (extension)', enabled: true, linkOnly: false }));
  const group = sources.filter(s => key(s) === provider);
  const source = group.find(s => s.identity.sourceId === choice) ?? group.find(s => s.aggregate) ?? group[0];
  function cancel() {
    activeRequest.current?.abort();
    activeRequest.current = null;
    load(false);
  }
  function clear() { cancel(); compare(undefined); show(undefined); review(undefined); fail(''); }
  useEffect(() => { clear(); }, [work, query]);
  function select(id: string) { clear(); setProvider(id); choose(''); }
  async function search(number = 1) {
    if (!source || !work || saving) return;
    cancel(); compare(undefined); review(undefined); fail(''); load(true);
    const controller = new AbortController();
    activeRequest.current = controller;
    try {
      const response = await csrfFetch('/api/extensions/browse', { method: 'POST', signal: controller.signal,
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ identity: source.identity, mode: 'search', query: query.trim(), page: number }) });
      if (!response.ok) throw new Error();
      const data: Page = await response.json();
      if (data.status !== 'Success' || data.hits.some(hit => !hit.reviewable)) throw new Error();
      if (!controller.signal.aborted) show({ ...data, number });
    } catch {
      if (!controller.signal.aborted) fail('Source unavailable. Retry the search or choose a different provider.');
    } finally { if (!controller.signal.aborted) load(false); }
  }
  async function link(hit: Result) {
    if (!work || saving || loading || target !== hit || hit.linked) return;
    save(true); fail('');
    try {
      const response = await csrfFetch('/api/extensions/link', { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ selection: hit.selection, workId: work }) });
      if (!response.ok) throw new Error();
      saved();
    } catch { fail('Unable to link this result. Check existing links and repeat the search.'); }
    finally { save(false); }
  }
  async function metadata(hit: Result, fields?: string[]) {
    if (!work || saving || loading || !hit.linked) return;
    save(true); fail('');
    try {
      const response = await csrfFetch('/api/extensions/metadata', { method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ selection: hit.selection, workId: work, revision: proposal?.revision, fields }) });
      if (!response.ok) throw new Error();
      if (fields) saved();
      else compare({ ...await response.json(), hit });
    } catch { fail('This result must be linked to this series at the installed revision. Check the link and search again.'); }
    finally { save(false); }
  }
  const languages = new Set(group.map(s => s.language)).size === group.length;
  const controls = source ? <div className="grid gap-2 sm:col-span-full">
    {group.length > 1 && <Select label={languages ? 'Language' : 'Source'} value={source.identity.sourceId}
      disabled={saving} onChange={id => { clear(); choose(id); }}
      options={group.map((s, index) => ({ value: s.identity.sourceId, label: languages
        ? ({ all: 'All languages', en: 'English', fr: 'French' } as Record<string, string>)[s.language] ?? s.language
        : s.name + ' (' + s.language + ') · ' + (index + 1) }))} />}
    <p className="m-0 text-sm text-muted">Search sends this title to {source.name}. Linking keeps your saved metadata and cover.</p>
  </div> : undefined;
  const results = <section aria-label="Extension metadata results" className="grid gap-2">
    {error && <p role="alert">{error}</p>}
    {loading && <p role="status">Searching extension…</p>}
    {page && !page.hits.length && <p>No matching titles.</p>}
    {proposal && source ? <Suspense fallback={<p>Loading field review…</p>}>
      <Fields title={title} provider={source.name} locked={saving} fields={proposal.fields}
        apply={keys => void metadata(proposal.hit, keys)} cancel={() => { compare(undefined); fail(''); }} />
    </Suspense> : page && source && <ul className="m-0 grid list-none gap-2 p-0">{page.hits.map(hit =>
      <MetadataResultCard key={hit.selection} candidate={{ provider: source.name + ' (' + source.language + ')',
        id: hit.selection, metadata: { title: hit.title, kind: 'manga', alternateTitle: null, alternateTitles: [],
          summary: hit.metadata?.description ?? null, status: hit.metadata?.status ?? null, totalChapters: null,
          totalVolumes: null, providerDetails: null, tags: [] } }}
        actions={hit.linked ? <Button disabled={saving || loading} variant="secondary"
          onClick={() => void metadata(hit)}>Review linked metadata</Button> : target === hit ? <div className="grid gap-2">
          <p>Link {hit.title} to {title}?</p>
          <Button disabled={saving || loading} onClick={() => void link(hit)}>Confirm link</Button>
          <Button disabled={saving} variant="secondary" onClick={() => review(undefined)}>Cancel</Button>
        </div> : <Button disabled={saving || loading} variant="secondary" onClick={() => review(hit)}>Review link</Button>} />
    )}</ul>}
    {!proposal && page && <div className="action-row">
      {page.number > 1 && <Button disabled={loading || saving} onClick={() => void search(page.number - 1)}>Previous</Button>}
      {page.hasNext && <Button disabled={loading || saving} onClick={() => void search(page.number + 1)}>Next</Button>}
    </div>}
  </section>;
  return { providers, select, controls, results, active: !!source, loading, saving, cancel, search };
}
