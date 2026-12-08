import { Link2 } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { MetadataResultCard, ProviderSearchForm, providerNames, providerSearchStatus, searchProviders } from './MetadataSearch';
import type { MetadataCandidate, ProviderIdentity, ProviderReview } from './MetadataSearch';
import { Button, Modal, ModalFooter } from './ui';

export function ProviderLinkSearch({ title, links, onSignedOut, onClose, prepare, onPick }: {
  title: string; links: ProviderIdentity[]; onSignedOut: () => void; onClose: () => void;
  prepare: (candidate: MetadataCandidate) => Promise<ProviderReview | null>;
  onPick: (candidate: MetadataCandidate, review: ProviderReview, selected: ProviderIdentity[]) => void | Promise<void>;
}) {
  const [query, setQuery] = useState(title);
  const request = useRef<AbortController | null>(null);
  useEffect(() => () => request.current?.abort(), []);
  const [results, setResults] = useState<MetadataCandidate[]>();
  const [confirm, setConfirm] = useState<{ candidate: MetadataCandidate; review: ProviderReview; selected: ProviderIdentity[]; replacements: ProviderIdentity[] }>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [warning, setWarning] = useState('');

  async function search(provider: string, exact: boolean) {
    setBusy(true);
    setError('');
    setWarning('');
    setResults(undefined);
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const result = await searchProviders(query, provider, {}, onSignedOut, exact, (snapshot, pending) => {
        if (controller.signal.aborted) return;
        setResults(snapshot.matches.filter(item => !!item.id));
        setWarning(providerSearchStatus(snapshot, pending));
      }, controller.signal);
      if (!result) return;
      setResults(result.matches.filter(item => !!item.id));
      setWarning(providerSearchStatus(result, []));
    } catch (failure) {
      if (!controller.signal.aborted) setError(failure instanceof Error ? failure.message : 'Could not search metadata providers.');
    } finally { if (!controller.signal.aborted) setBusy(false); }
  }

  async function apply(candidate: MetadataCandidate, review: ProviderReview, selected: ProviderIdentity[]) {
    setError('');
    setBusy(true);
    try {
      await onPick(candidate, review, selected);
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not add the provider link.');
    } finally { setBusy(false); }
  }

  async function pick(candidate: MetadataCandidate, all: boolean) {
    setBusy(true);
    setError('');
    try {
      const review = await prepare(candidate);
      if (!review) return;
      const selected = all ? review.links : review.links.filter(link => link.provider === candidate.provider);
      const replacements = selected.filter(item => links.some(link => link.provider === item.provider && link.id !== item.id));
      if (replacements.length) setConfirm({ candidate, review, selected, replacements });
      else await apply(candidate, review, selected);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not prepare provider links.');
    } finally { setBusy(false); }
  }

  return <Modal title={confirm ? 'Review link replacements' : 'Find provider links'} wide
    onClose={() => { if (!busy) { if (confirm) setConfirm(undefined); else onClose(); } }}>
    {error && <p role="alert">{error}</p>}
    {confirm ? <>
      <ul className="grid gap-2">
        {confirm.replacements.map(item => <li key={item.provider}>{providerNames[item.provider] ?? item.provider} · {
          links.find(link => link.provider === item.provider)?.id} → {item.id}</li>)}
      </ul>
      <ModalFooter>
        <Button variant="ghost" disabled={busy} onClick={() => setConfirm(undefined)}>Back</Button>
        <Button disabled={busy} onClick={() => void apply(confirm.candidate, confirm.review, confirm.selected)}>Apply link changes</Button>
      </ModalFooter>
    </> : <>
      <ProviderSearchForm query={query} setQuery={setQuery} busy={busy} onSignedOut={onSignedOut} onSubmit={(provider, exact) => void search(provider, exact)} />
      {warning && <p role="status">{warning}</p>}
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
      </ul> : !busy && <p>No provider matches found.</p>)}
    </>}
  </Modal>;
}
