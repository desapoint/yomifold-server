import { Link2 } from 'lucide-react';
import { useRef, useState } from 'react';
import { MetadataResultCard, ProviderSearchForm, providerNames, ProviderSearchProgress, searchProviders, useProviderSearchSession } from './MetadataSearch';
import type { MetadataCandidate, ProviderIdentity, ProviderReview } from './MetadataSearch';
import { Button, Modal, ModalFooter } from './ui';

export function ProviderLinkSearch({ title, links, onSignedOut, onClose, prepare, onPick }: {
  title: string; links: ProviderIdentity[]; onSignedOut: () => void; onClose: () => void;
  prepare: (candidate: MetadataCandidate, selected: ProviderIdentity[]) => Promise<ProviderReview | null>;
  onPick: (candidate: MetadataCandidate, review: ProviderReview, selected: ProviderIdentity[]) => void | Promise<void>;
}) {
  const [query, setQuery] = useState(title);
  const searchSession = useProviderSearchSession();
  const lastSearch = useRef<{ query: string; exact: boolean } | null>(null);
  const [results, setResults] = useState<MetadataCandidate[]>();
  const [confirm, setConfirm] = useState<{ candidate: MetadataCandidate; selected: ProviderIdentity[]; replacements: ProviderIdentity[] }>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  async function search(provider: string, exact: boolean, searchQuery = query, retry = false) {
    if (busy) return;
    const { controller, resume } = searchSession.begin(retry ? provider : undefined);
    lastSearch.current = { query: searchQuery, exact };
    setError('');
    if (!retry) setResults(undefined);
    let interrupted = false;
    try {
      const result = await searchProviders(searchQuery, provider, {}, onSignedOut, exact, (snapshot, pending, token) => {
        if (searchSession.accept(controller, snapshot, pending, provider, token)) setResults(snapshot.matches.filter(item => !!item.id));
      }, controller.signal, resume);
      if (result && searchSession.accept(controller, result, [], provider)) setResults(result.matches.filter(item => !!item.id));
    } catch (failure) {
      interrupted = true;
      if (searchSession.current(controller)) setError(failure instanceof Error ? failure.message : 'Could not search metadata providers.');
    } finally { searchSession.finish(controller, interrupted); }
  }

  async function apply(candidate: MetadataCandidate, selected: ProviderIdentity[]) {
    searchSession.cancel();
    setError('');
    setBusy(true);
    try {
      const review = await prepare(candidate, selected);
      if (!review) return;
      await onPick(candidate, review, review.links);
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not add the provider link.');
    } finally { setBusy(false); }
  }

  function pick(candidate: MetadataCandidate, all: boolean) {
    if (busy || !candidate.id) return;
    setError('');
    const primary = { provider: candidate.provider, id: candidate.id };
    const related = all ? Object.entries(candidate.upstream ?? {}).flatMap(([provider, item]) =>
      provider === candidate.provider ? [] : [{ provider, id: item.id }]) : [];
    const selected = [primary, ...related].filter(item => !links.some(link => link.provider === item.provider && link.id === item.id));
    if (!selected.length) { onClose(); return; }
    const replacements = selected.filter(item => links.some(link => link.provider === item.provider));
    if (replacements.length) setConfirm({ candidate, selected, replacements });
    else void apply(candidate, selected);
  }

  return <Modal title={confirm ? 'Review link replacements' : 'Find provider links'} wide
    onClose={() => { if (!busy) { if (confirm) setConfirm(undefined); else { searchSession.cancel(); onClose(); } } }}>
    {error && <p role="alert">{error}</p>}
    {confirm ? <>
      <ul className="grid gap-2">
        {confirm.replacements.map(item => <li key={item.provider}>{providerNames[item.provider] ?? item.provider} · {
          links.find(link => link.provider === item.provider)?.id} → {item.id}</li>)}
      </ul>
      <ModalFooter>
        <Button variant="ghost" disabled={busy} onClick={() => setConfirm(undefined)}>Back</Button>
        <Button disabled={busy} onClick={() => void apply(confirm.candidate, confirm.selected)}>Apply link changes</Button>
      </ModalFooter>
    </> : <>
      <ProviderSearchForm query={query} setQuery={setQuery} busy={busy} searching={searchSession.searching} onCancel={searchSession.cancel}
        onSignedOut={onSignedOut} onSubmit={(provider, exact) => void search(provider, exact)} />
      <ProviderSearchProgress statuses={searchSession.statuses} searching={searchSession.searching} locked={busy}
        onRetry={searchSession.canRetry ? provider => { if (lastSearch.current) void search(provider, lastSearch.current.exact, lastSearch.current.query, true); } : undefined} />
      {results && (results.length ? <ul aria-label="Provider candidates" className="m-0 mt-3 grid list-none gap-2 p-0">
        {results.map(item => {
          const multiple = Object.keys(item.upstream ?? {}).length > 0;
          const replaces = links.some(link => link.provider === item.provider && link.id !== item.id);
          return <MetadataResultCard key={item.provider + '/' + item.id} candidate={item} actions={<>
            <Button icon={Link2} variant={multiple ? 'secondary' : 'primary'} disabled={busy} onClick={() => void pick(item, false)}>
              {multiple ? 'This provider only' : replaces ? 'Replace link' : 'Link this entry'}
            </Button>
            {multiple && <Button disabled={busy} onClick={() => void pick(item, true)}>Add all</Button>}
          </>} />;
        })}
      </ul> : !searchSession.searching && searchSession.statuses.every(item => item.state === 'complete') && <p>No provider matches found.</p>)}
    </>}
  </Modal>;
}
