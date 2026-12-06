import { ImageIcon, RefreshCw } from 'lucide-react';
import { useToast } from './Toast';
import { useEffect, useRef, useState } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { providerNames, useProviderArtwork } from './MetadataSearch';
import { usePageOffset } from './PageSize';
import { CoverPreview, ProviderCoverPreview } from './SeriesCover';
import type { Metadata } from './SeriesInfo';
import { Button, Modal, ModalFooter } from './ui';

export type CoverChoice = { kind: 'automatic' } | { kind: 'local'; candidateId: string } | { kind: 'anilist'; providerId: number } | { kind: 'provider'; sourceKey: string; source?: string; id?: string; preview?: RemoteCoverOption } | { kind: 'remote'; source: string; id: string };
export type CoverDraftProps = {
  coverDraft?: CoverChoice;
  onCoverDraftChange?: (choice: CoverChoice | undefined) => void | Promise<boolean>;
};

export type RemoteCoverOption = { provider: string; id: string; label: string; thumbnail: string; large?: string | null };
type Candidate = { id: string; label: string };
type Options = {
  total: number; items: Candidate[]; preferredLabel: string | null; preferredCandidateId: string | null;
  hasCachedAniListCover: boolean; hasLocalCover: boolean; hasMetadata: boolean; aniListProviderId: number | null;
  aniListCoverUrl: string | null; aniListCoverLargeUrl: string | null; guessedCover: Candidate | null; releaseCover: Candidate | null;
};
type LatestCover = { src: string; revision: string; digest: string; width: string | null; height: string | null; matches: boolean;
  provider: string; id: string; label: string };

export type CoverPickerProps = CoverDraftProps & {
  url: string; title?: string; candidate?: Metadata; published?: boolean; fileId?: string; stage?: boolean; hideProvider?: boolean;
  onSignedOut: () => void; onSaved: () => void; revision?: number;
};

const automatic: CoverChoice = { kind: 'automatic' };
const frame = 'h-36 w-24 max-w-full rounded-lg sm:h-48 sm:w-32 [&_img]:object-contain';
const pressed = 'aria-pressed:border-accent aria-pressed:bg-nav-active';
const card = 'grid min-w-0 auto-rows-min content-start justify-items-center gap-2 rounded-lg border border-line bg-inset p-3 text-center';

export const seriesCoverUrl = (rootId: string, seriesKey: string) => `${ROOTS_URL}/${rootId}/series/${seriesKey}`;

export function saveSeriesCoverPreference(url: string, choice: CoverChoice, token: string, published = false) {
  const headers = { 'X-CSRF-Token': token };
  if (choice.kind === 'provider') throw new Error('Save the metadata review to apply this cover.');
  if (choice.kind === 'remote') return fetch(url + '/provider-covers', { method: 'PUT',
    headers: { ...headers, 'Content-Type': 'application/json' }, body: JSON.stringify({provider: choice.source, id: choice.id}) });
  return fetch(url + '/cover-preference?published=' + published, choice.kind === 'automatic'
    ? { method: 'DELETE', headers }
    : {
        method: 'PUT',
        headers: { ...headers, 'Content-Type': 'application/json' },
        body: JSON.stringify(choice.kind === 'anilist'
          ? { useProvider: true, providerId: choice.providerId }
          : { candidateId: choice.candidateId }),
      });
}

export function coverForMatch(draft: CoverChoice | undefined, providerId: number | null | undefined, sourceKey?: string) {
  if (draft?.kind === 'provider') return draft.sourceKey === sourceKey ? draft : undefined;
  return draft?.kind === 'anilist' && draft.providerId !== providerId ? undefined : draft;
}

// A remote cover belongs to a provider-qualified identity, not a title or a numeric ID alone.
export function coverForMetadata(choice: CoverChoice | undefined, metadata?: Metadata): CoverChoice | undefined {
  if (!choice) return undefined;
  if (choice.kind === 'provider') {
    if (!metadata?.sourceKey) return undefined;
    const links = metadata.providerLinks ?? metadata.references ?? [];
    const linked = links.some(link => link.provider === choice.source && link.id === choice.id);
    if (choice.source && choice.id && !linked) return undefined;
    if (choice.sourceKey !== metadata.sourceKey && !linked) return undefined;
    return { ...choice, sourceKey: metadata.sourceKey };
  }
  return coverForMatch(choice, metadata?.providerId, metadata?.sourceKey);
}

function sameChoice(left?: CoverChoice, right?: CoverChoice) {
  if (!left || !right || left.kind !== right.kind) return false;
  if (left.kind === 'local') return right.kind === 'local' && left.candidateId === right.candidateId;
  if (left.kind === 'anilist') return right.kind === 'anilist' && left.providerId === right.providerId;
  if (left.kind === 'provider') return right.kind === 'provider' && left.sourceKey === right.sourceKey && left.source === right.source && left.id === right.id;
  if (left.kind === 'remote') return right.kind === 'remote' && left.source === right.source && left.id === right.id;
  return true;
}

export function ChooseSeriesCover({ iconOnly, ...props }: CoverPickerProps & { iconOnly?: boolean }) {
  const [open, setOpen] = useState(false);
  return <>
    <Button type="button" variant={iconOnly ? 'ghost' : 'secondary'} icon={ImageIcon}
      aria-label={iconOnly && props.title ? 'Choose cover for ' + props.title : 'Choose cover'}
      title={coverForMetadata(props.coverDraft, props.candidate) ? 'Choose cover · choice saved for review' : 'Choose cover'}
      className={iconOnly ? 'size-11 shrink-0 px-0 py-0' : undefined}
      onClick={() => setOpen(true)}>{!iconOnly && 'Choose cover'}</Button>
    {open && <Modal title="Choose series cover" wide onClose={() => setOpen(false)}>
      <SeriesCoverPicker {...props} pinActions />
    </Modal>}
  </>;
}

export function SeriesCoverPicker({ url, title, candidate, published, fileId, stage, hideProvider, coverDraft, onCoverDraftChange,
  onSignedOut, onSaved, revision = 0, pinActions = false, onSelectionChange }: CoverPickerProps & { pinActions?: boolean; onSelectionChange?: (choice?: CoverChoice) => void }) {
  const [options, setOptions] = useState<Options | null>(null);
  const { offset, setOffset, pageSize } = usePageOffset();
  const [browse, setBrowse] = useState(false);
  const [browseRemote, setBrowseRemote] = useState(false);
  const [remotePreview, setRemotePreview] = useState<string>();
  const [linkedCovers, setLinkedCovers] = useState<RemoteCoverOption[]>();
  const [remoteError, setRemoteError] = useState(false);
  const [coverSelection, setSelection] = useState<CoverChoice>();
  const [local, setLocal] = useState<Candidate>();
  const [version, setVersion] = useState(() => Date.now());
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(false);
  const coverRequest = useRef<AbortController>(null);
  const [checkedCover, setLatestCover] = useState<LatestCover>();
  const notify = useToast();
  const [error, setError] = useState('');
  const scope = '?published=' + Boolean(published);
  const query = scope + '&offset=' + offset + '&limit=' + pageSize + (fileId ? '&fileId=' + encodeURIComponent(fileId) : '');
  useEffect(() => () => { if (checkedCover) URL.revokeObjectURL(checkedCover.src); }, [checkedCover]);
  useEffect(() => () => coverRequest.current?.abort(), []);

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url + '/cover-options' + query, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const loaded = await response.json() as Options;
      if (request.signal.aborted) return;
      if (offset > 0 && offset >= loaded.total)
        setOffset(Math.max(0, Math.floor((loaded.total - 1) / pageSize) * pageSize));
      else
        setOptions(loaded);
    }
    void load().catch(() => { if (!request.signal.aborted) setError('Could not load cover options.'); });
    return () => request.abort();
  }, [url, query, version, revision, onSignedOut, offset, pageSize, setOffset]);

  const providerId = candidate?.providerId ?? options?.aniListProviderId;
  const selection = candidate ? coverForMetadata(coverSelection, candidate) : coverForMatch(coverSelection, providerId);
  const cachedProvider = !candidate?.sourceKey && options?.hasCachedAniListCover && providerId === options.aniListProviderId
    ? url + '/cover?revision=' + version : undefined;
  const staging = !!onCoverDraftChange && (stage || !options?.hasMetadata ||
    !!candidate?.providerId && candidate.providerId !== options?.aniListProviderId);
  const saved: CoverChoice | undefined = !options ? undefined : options.preferredCandidateId
    ? { kind: 'local', candidateId: options.preferredCandidateId }
    : options.hasCachedAniListCover && options.aniListProviderId
      ? { kind: 'anilist', providerId: options.aniListProviderId }
      : options.preferredLabel ? undefined : automatic;
  const draft = staging ? candidate ? coverForMetadata(coverDraft, candidate) : coverForMatch(coverDraft, providerId) : undefined;
  const selected = selection ?? draft ?? saved;
  const linkedArtwork = useProviderArtwork(url, !!published, candidate?.providerLinks ?? [], candidate?.remoteCovers,
    onSignedOut, staging && !hideProvider);
  const remoteCovers = hideProvider ? [] : staging && candidate?.providerLinks?.length ?
    [...(candidate.remoteCovers ?? []).filter(cover => candidate.providerLinks?.some(link => link.provider === cover.provider && link.id === cover.id)),
      ...linkedArtwork.covers.filter(cover => !candidate.remoteCovers?.some(known => known.provider === cover.provider && known.id === cover.id))]
    : candidate?.remoteCovers ?? linkedCovers ?? [];
  const remoteKey = selected?.kind === 'provider' || selected?.kind === 'remote' ? selected.source : remoteCovers[0]?.provider ?? candidate?.coverSource;
  const remote = remoteCovers.find(cover => cover.provider === (remotePreview ?? remoteKey)) ??
    (selected?.kind === 'provider' && !remotePreview ? selected.preview : undefined) ?? remoteCovers[0];
  const latestCover = checkedCover && remote?.provider === checkedCover.provider && remote.id === checkedCover.id ? checkedCover : undefined;
  const providerSrc = hideProvider ? undefined : latestCover?.src ?? remote?.thumbnail ?? (published && !staging ? undefined : cachedProvider) ??
    (candidate ? candidate.providerDetails?.coverUrl : options?.aniListCoverUrl);
  const providerLarge = latestCover?.src ?? (remote ? remote.large ?? remote.thumbnail :
    cachedProvider ?? (candidate ? candidate.providerDetails?.coverLargeUrl : options?.aniListCoverLargeUrl));
  const sourceLabel = latestCover?.label ?? remote?.label ?? (candidate?.coverSource ? providerNames[candidate.coverSource] ?? candidate.coverSource : 'AniList');

  function remoteChoice(cover: RemoteCoverOption): CoverChoice {
    return staging && candidate?.sourceKey ? { kind: 'provider', sourceKey: candidate.sourceKey, source: cover.provider, id: cover.id, preview: cover } :
      { kind: 'remote', source: cover.provider, id: cover.id };
  }

  const provider: CoverChoice | undefined = hideProvider ? undefined : remote ? remoteChoice(remote) : published && !staging ? undefined : candidate?.sourceKey ?
    candidate.coverSource && providerSrc ? { kind: 'provider', sourceKey: candidate.sourceKey } : undefined :
    providerId && providerSrc ? { kind: 'anilist', providerId } : undefined;
  const canLoadRemote = !!published && !staging && !candidate?.sourceKey && !hideProvider;
  useEffect(() => {
    if (!canLoadRemote) return;
    const request = new AbortController();
    setLinkedCovers(undefined);
    setRemoteError(false);
    void fetch(url + '/provider-covers', { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (response.status === 404) { setLinkedCovers([]); return; }
      if (!response.ok) throw new Error();
      const covers = await response.json() as RemoteCoverOption[];
      if (!request.signal.aborted) setLinkedCovers(covers);
    }).catch(() => { if (!request.signal.aborted) setRemoteError(true); });
    return () => request.abort();
  }, [canLoadRemote, onSignedOut, url, revision]);

  const automaticCandidate = options?.guessedCover ?? (!options?.hasLocalCover ? options?.items[0] : undefined);
  const previewAutomatic = selection?.kind === 'automatic' || !selection && draft?.kind === 'automatic';
  const localCandidate = previewAutomatic ? automaticCandidate : local ?? options?.releaseCover ?? (selected?.kind === 'local'
    ? { id: selected.candidateId, label: options?.items.find(item => item.id === selected.candidateId)?.label ?? 'Selected local cover' }
    : automaticCandidate);
  const localChoice: CoverChoice = localCandidate ? { kind: 'local', candidateId: localCandidate.id } : automatic;
  const localSrc = localCandidate ? url + '/cover-options/' + localCandidate.id + scope
    : options?.hasLocalCover ? url + '/cover?localOnly=true&revision=' + version : undefined;
  const reviewedRemote = selection?.kind === 'remote' && latestCover && selection.source === latestCover.provider && selection.id === latestCover.id ? latestCover : undefined;
  const canSave = !!options && (staging || options.hasMetadata) && !!selection &&
    (selection.kind === 'automatic' || !!reviewedRemote && !reviewedRemote.matches ||
      !sameChoice(selection, staging ? draft : saved));
  const refreshUrl = (provider: string, id: string) => url + '/provider-covers/' + encodeURIComponent(provider) + '/' + encodeURIComponent(id) + '/refresh';

  function select(choice: CoverChoice) {
    if (choice.kind === 'automatic') setLocal(undefined);
    setSelection(choice);
    onSelectionChange?.(choice);
    setError('');
  }

  async function checkLatest() {
    if (!remote || !canLoadRemote || checking || busy) return;
    const checked = remote;
    const request = new AbortController();
    coverRequest.current = request;
    setChecking(true);
    try {
      const response = await fetch(refreshUrl(checked.provider, checked.id), {method: 'POST', headers: {'X-CSRF-Token': await getCsrfToken()}, signal: request.signal});
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not check the provider cover.');
      }
      const digest = response.headers.get('X-Cover-Digest');
      const revision = response.headers.get('X-Cover-Revision');
      if (!digest || !revision) throw new Error('Could not verify the provider cover.');
      const matches = response.headers.get('X-Cover-Matches') === 'true';
      const blob = await response.blob();
      if (request.signal.aborted) return;
      setLatestCover({src: URL.createObjectURL(blob), digest, revision, matches,
        provider: checked.provider, id: checked.id, label: checked.label,
        width: response.headers.get('X-Cover-Width'), height: response.headers.get('X-Cover-Height')});
      if (!matches) select({kind: 'remote', source: checked.provider, id: checked.id});
    } catch (reason) {
      if (!request.signal.aborted) notify('error', reason instanceof Error ? reason.message : 'Could not check the provider cover.');
    } finally {
      if (!request.signal.aborted) setChecking(false);
      coverRequest.current = null;
    }
  }

  async function save() {
    if (!selection || !canSave || busy || checking) return;
    setBusy(true);
    setError('');
    try {
      if (staging && onCoverDraftChange) {
        if (await onCoverDraftChange(selection) === false) return;
        setSelection(undefined);
        onSelectionChange?.(undefined);
        notify('info', 'Cover choice saved to this review.');
        return;
      }
      const token = await getCsrfToken();
      const response = reviewedRemote && !reviewedRemote.matches
        ? await fetch(refreshUrl(reviewedRemote.provider, reviewedRemote.id), { method: 'PUT', headers: {'X-CSRF-Token': token, 'Content-Type': 'application/json'},
          body: JSON.stringify({revision: reviewedRemote.revision, digest: reviewedRemote.digest}) })
        : await saveSeriesCoverPreference(url, selection, token, published);
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not save the series cover. Reopen the cover options and try again.');
      }
      const selectedRemote = selection.kind === 'remote' ? remoteCovers.find(item => item.provider === selection.source) : undefined;
      setOptions(current => current && { ...current,
        preferredCandidateId: selection.kind === 'local' ? selection.candidateId : null,
        hasCachedAniListCover: selection.kind === 'anilist',
        preferredLabel: selectedRemote ? selectedRemote.label + ' cover' : selection.kind === 'anilist' ? 'AniList cover' : selection.kind === 'local' ? localCandidate?.label ?? 'Local cover' : null,
      });
      setSelection(undefined);
      setLatestCover(undefined);
      onCoverDraftChange?.(undefined);
      onSelectionChange?.(undefined);
      setVersion(value => value + 1);
      notify('success', 'Series cover saved.');
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save the series cover.');
    } finally {
      setBusy(false);
    }
  }

  function choiceStatus(choice: CoverChoice) {
    if (sameChoice(choice, draft)) return 'Selected for this review';
    if (choice.kind === 'remote' && latestCover && choice.source === latestCover.provider && choice.id === latestCover.id && !latestCover.matches)
      return 'Updated ' + latestCover.label + ' cover';
    if (options?.hasMetadata && (sameChoice(choice, saved) ||
      saved?.kind === 'automatic' && choice.kind === 'local' && choice.candidateId === options.guessedCover?.id))
      return 'Current series cover';
    return null;
  }

  const actions = <>
    {options?.preferredLabel && <div className="mr-auto flex min-w-0 items-center gap-2">
      {!saved && <CoverPreview src={url + '/cover?revision=' + version} title={title ?? 'Series'} className="h-11 w-8 rounded" />}
      <span className="text-sm text-muted wrap-anywhere">Current cover · {options.preferredLabel}</span>
    </div>}
    {(options?.hasLocalCover || options?.preferredLabel || draft) &&
      <Button variant="ghost" aria-pressed={sameChoice(selected, automatic)} disabled={busy || checking} onClick={() => select(automatic)}>
        Use automatic cover
      </Button>}
    <Button disabled={!canSave || busy || checking} onClick={() => void save()}>
      {busy ? 'Saving…' : staging ? 'Keep for review' : 'Save cover'}
    </Button>
  </>;

  return <section aria-label="Series cover choices" className="grid min-w-0 gap-3">
    {!options && !error && <p role="status" className="m-0 text-sm text-muted">Loading covers…</p>}
    <div className="grid grid-cols-2 gap-2 sm:gap-4">
      <section aria-label="Local file cover" className={card}>
        <h3 className="m-0 text-sm font-semibold">Local cover</h3>
        <CoverPreview src={localSrc} title={localCandidate?.label ?? title ?? 'Series'} className={frame} source="local" />
        <p className="m-0 text-xs text-muted wrap-anywhere">{localCandidate?.label ?? (localSrc ? 'Guessed from local files' : 'No local cover found')}</p>
        <Button variant="secondary" size="compact" className={`max-w-full whitespace-normal ${pressed}`} disabled={!localSrc || busy || checking}
          aria-pressed={sameChoice(selected, localChoice)} onClick={() => select(localChoice)}>Use local cover</Button>
        {(options?.total ?? 0) > 0 && <Button variant="ghost" size="compact" className="max-w-full whitespace-normal"
          aria-expanded={browse} onClick={() => setBrowse(value => !value)}>{browse ? 'Hide local covers' : 'Browse local covers'}</Button>}
        {choiceStatus(localChoice) && <span className="text-xs font-medium text-accent-readable">{choiceStatus(localChoice)}</span>}
      </section>
      <section aria-label="Remote cover" className={card}>
        <h3 className="m-0 text-sm font-semibold">Remote cover</h3>
        <ProviderCoverPreview source={sourceLabel} src={providerSrc ?? undefined} largeSrc={providerLarge ?? undefined}
          title={candidate?.title ?? title ?? 'Series'} className={frame} />
        <p className="m-0 text-xs text-muted wrap-anywhere">{providerSrc ? sourceLabel : linkedArtwork.loading ? 'Loading provider covers…' : linkedArtwork.failed ? 'Some provider covers could not be loaded' : 'No provider cover available'}</p>
        {latestCover?.width && latestCover.height && <p className="m-0 text-xs text-muted">{latestCover.width} × {latestCover.height}</p>}
        <Button variant="secondary" size="compact" className={`max-w-full whitespace-normal ${pressed}`} disabled={!provider || busy || checking}
          aria-pressed={sameChoice(selected, provider)} onClick={() => { if (provider) select(provider); }}>Use remote cover</Button>
        {!hideProvider && (remoteCovers.length > 0 || !!providerSrc || canLoadRemote) && <Button variant="ghost" size="compact"
          className="max-w-full whitespace-normal" aria-expanded={browseRemote} onClick={() => setBrowseRemote(value => !value)}>
          {browseRemote ? 'Hide remote covers' : 'Browse remote covers'}
        </Button>}
        {canLoadRemote && remote &&
          <Button variant="ghost" size="compact" icon={RefreshCw} className="max-w-full whitespace-normal" disabled={busy || checking}
            onClick={() => void checkLatest()}>{checking ? 'Checking provider…' : 'Check for updated cover'}</Button>}
        {provider && choiceStatus(provider) && <span className="text-xs font-medium text-accent-readable">{choiceStatus(provider)}</span>}
      </section>
    </div>
    {browse && options && <div className="grid gap-2 rounded-lg border border-line p-3">
      <ul className="m-0 grid list-none gap-2 p-0 sm:grid-cols-2" role="list" aria-label="Available local covers">
        {options.items.map(item => {
          const choice = { kind: 'local', candidateId: item.id } as const;
          return <li key={item.id} className="flex min-w-0 items-center gap-2">
            <CoverPreview src={url + '/cover-options/' + item.id + scope} title={item.label} className="h-14 w-10 rounded" />
            <Button variant="ghost" size="compact" align="start" className={`min-w-0 whitespace-normal text-start ${pressed}`}
              aria-pressed={sameChoice(selected, choice)} disabled={busy} onClick={() => { setLocal(item); select(choice); }}>
              <span className="min-w-0 wrap-anywhere">{item.label}{choiceStatus(choice) && <small className="block text-muted">{choiceStatus(choice)}</small>}</span>
            </Button>
          </li>;
        })}
      </ul>
      {options.total > pageSize && <div className="action-row" aria-label="Cover pages">
        <Button variant="secondary" size="compact" disabled={busy || offset === 0} onClick={() => setOffset(offset - pageSize)}>Previous</Button>
        <span className="text-sm text-muted">{offset + 1}–{Math.min(offset + pageSize, options.total)} of {options.total}</span>
        <Button variant="secondary" size="compact" disabled={busy || offset + pageSize >= options.total} onClick={() => setOffset(offset + pageSize)}>Next</Button>
      </div>}
    </div>}
    {browseRemote && <div className="grid gap-2 rounded-lg border border-line p-3">
      {canLoadRemote && linkedCovers === undefined && <p role="status" className="m-0 text-sm text-muted">
        {remoteError ? 'Could not load remote covers.' : 'Loading remote covers…'}
      </p>}
      {!remoteCovers.length && (!canLoadRemote || linkedCovers !== undefined) && (
        providerSrc && provider ? <div className="flex items-center gap-2 rounded-lg border border-line bg-inset p-2">
          <ProviderCoverPreview title={title ?? 'Series'} source={sourceLabel} src={providerSrc} largeSrc={providerLarge ?? undefined} className="h-14 w-10 shrink-0 rounded" />
          <span>{sourceLabel}</span>
        </div> : <p className="m-0 text-sm text-muted">No covers found from linked providers.</p>)}
      {!!remoteCovers.length && <ul className="m-0 grid list-none gap-2 p-0 sm:grid-cols-2" aria-label="Available remote covers">
        {remoteCovers.map(cover => {
          const choice = remoteChoice(cover);
          return <li key={cover.provider} className="flex min-w-0 items-center gap-2 rounded-lg border border-line bg-inset p-2">
            <ProviderCoverPreview title={title ?? 'Series'} source={cover.label} src={cover.thumbnail} largeSrc={cover.large ?? undefined}
              className="h-14 w-10 shrink-0 rounded" />
            <Button variant="ghost" size="compact" align="start" className={`min-w-0 flex-1 whitespace-normal text-start ${pressed}`}
              aria-pressed={remote?.provider === cover.provider} disabled={busy || checking}
              onClick={() => { setLatestCover(undefined); setRemotePreview(cover.provider); }}>
              <span>{cover.label}{choiceStatus(choice) && <small className="block text-muted">{choiceStatus(choice)}</small>}</span>
            </Button>
          </li>;
        })}
      </ul>}
    </div>}
    {pinActions ? <ModalFooter>{actions}</ModalFooter> : <div className="action-row justify-end">{actions}</div>}
    {staging && <p className="m-0 text-sm text-muted">This choice applies when you confirm the match or save the series metadata.</p>}
    {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
  </section>;
}
