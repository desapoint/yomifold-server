import type { BrowseOption } from './SourceBrowser';
import { AlertTriangle, Download, Package, Plus, RefreshCw, Server, ShieldCheck, Trash2 } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { csrfFetch } from './api';
import { Select } from './Select';
import { useToast } from './Toast';
import { ActionLink, Button, FormGroup, Modal, ModalFooter, SearchField, SectionHeader, SegmentedControl, WorkspaceLoading } from './ui';

const endpoint = '/api/extensions';
const tabs = [{ value: 'catalog', label: 'Catalog' }, { value: 'installed', label: 'Installed' },
  { value: 'repositories', label: 'Repositories' }] as const;
const installOptions = [{ value: 'all', label: 'All extensions' }, { value: 'true', label: 'Installed only' },
  { value: 'false', label: 'Not installed' }] as const;
const pageSize = 30;
type Tab = typeof tabs[number]['value'];
type InstallFilter = typeof installOptions[number]['value'];
type Source = { id: string; name: string; language: string };
type Repository = { id: string; url: string; name: string; signer: string; refreshedAt: string | null; status: string };
type Entry = { hasIcon?: boolean; repositoryId: string; packageName: string; name: string; versionCode: number; versionName: string;
  libraryVersion: string; signer: string; languages: string[]; sources: Source[]; installed: boolean; updateAvailable: boolean; compatible: boolean; catalogOnly?: boolean };
type Stored = { catalogue?: { active: boolean; token: string; operations: string[]; destinations: string[]; entry?: string; count: number; inventoryHash?: string; dex?: string }; hasIcon?: boolean; repositoryId: string; repositoryUrl: string; packageName: string; name: string; versionCode: number;
  versionName: string; signer: string; sha256: string; sources: Source[]; state: string };
type Snapshot = { browseSources?: BrowseOption[]; enabled: boolean; lockedOff?: boolean; verificationAvailable: boolean; runtimeAvailable: boolean; status: string;
  repositories: Repository[]; catalog: Entry[]; installed: Stored[]; catalogTotal?: number; catalogTruncated?: boolean; catalogLanguages?: string[] };
type Inspection = { url: string; name: string; signer: string; extensionCount: number };
type Confirmation = { kind: 'install'; entry: Entry } | { kind: 'remove'; repository: Repository } | { kind: 'uninstall'; entry: Stored };

function ExtensionIcon({ entry }: { entry: Entry | Stored }) {
  const [loaded, setLoaded] = useState(false);
  const src = `${endpoint}/repositories/${encodeURIComponent(entry.repositoryId)}/icons/${encodeURIComponent(entry.packageName)}`;
  return <span aria-hidden="true" className="relative grid size-10 shrink-0 place-items-center rounded-lg bg-muted/10 text-muted">
    {!loaded && <Package size={21} />}
    {entry.hasIcon && <img src={src} alt="" width={40} height={40} loading="lazy" decoding="async" fetchPriority="low"
      className={`absolute inset-0 size-10 rounded-lg object-contain ${loaded ? '' : 'opacity-0'}`}
      onLoad={() => setLoaded(true)} onError={() => setLoaded(false)} />}
  </span>;
}

const languageNames = new Intl.DisplayNames(['en'], { type: 'language' });
function languageLabel(value: string) {
  try {
    const name = languageNames.of(value);
    return name && name.toLowerCase() !== value.toLowerCase() ? `${name} (${value})` : value;
  } catch { return value; }
}
function readableDate(date: string | null) {
  if (!date) return 'Never refreshed';
  const parsed = new Date(date);
  return Number.isNaN(parsed.getTime()) ? 'Unknown refresh time' : parsed.toLocaleString();
}
async function responseError(response: Response, fallback: string) {
  const problem = await response.json().catch(() => null) as { message?: unknown; error?: unknown; title?: unknown; detail?: unknown } | null;
  const message = [problem?.message, problem?.detail, problem?.error, problem?.title]
    .find((item): item is string => typeof item === 'string' && item.trim().length > 0);
  return new Error(message?.slice(0, 1000) || fallback);
}
function Detail({ label, value }: { label: string; value: string }) {
  return <div className="grid min-w-0 gap-1">
    <span className="text-xs font-semibold text-muted">{label}</span>
    <code className="block break-all text-sm text-ink">{value}</code>
  </div>;
}
function Signer({ signer }: { signer: string }) { return <Detail label="Repository signer (SHA-256)" value={signer} />; }
function Sources({ sources }: { sources: Source[] }) {
  const [open, setOpen] = useState(false);
  return <details className="min-w-0 rounded-lg border border-line bg-inset px-3 py-2" onToggle={event => setOpen(event.currentTarget.open)}>
    <summary className="min-h-8 cursor-pointer text-sm font-semibold text-ink">
      {sources.length.toLocaleString()} declared {sources.length === 1 ? 'source' : 'sources'}
    </summary>
    {open && <>
      <p className="m-0 my-2 text-xs text-muted">Source identities come from the repository catalog. Browse lists supported revisions.</p>
      {sources.length === 0 ? <p className="m-0 text-sm text-muted">No declared source identities.</p>
        : <ul className="m-0 grid max-h-72 list-none gap-2 overflow-auto p-0" role="list">
          {sources.map((source, index) => <li key={`${source.id}:${index}`} className="min-w-0 border-t border-line pt-2 text-sm">
            <div className="flex flex-wrap items-baseline justify-between gap-x-2">
              <span className="font-semibold wrap-anywhere">{source.name}</span>
              <span className="text-muted">{languageLabel(source.language)}</span>
            </div>
            <code className="block break-all text-xs text-muted">ID: {source.id}</code>
          </li>)}
        </ul>}
    </>}
  </details>;
}
function StatusCard({ label, value, positive, icon: Icon }: {
  label: string; value: string; positive: boolean; icon: typeof Server;
}) {
  return <div className="flex min-w-0 items-start gap-2 rounded-lg border border-line bg-inset p-3">
    <Icon className="mt-0.5 size-4 shrink-0 text-nav-icon" aria-hidden="true" />
    <div className="grid min-w-0 gap-1 text-sm">
      <span className="text-muted">{label}</span>
      <strong className={positive ? 'text-positive' : 'text-warning'}>{value}</strong>
    </div>
  </div>;
}

export function ExtensionRepositories({ onSignedOut }: { onSignedOut: () => void }) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [tab, setTab] = useState<Tab>('catalog');
  const [search, setSearch] = useState('');
  const [language, setLanguage] = useState('all');
  const [installation, setInstallation] = useState<InstallFilter>('all');
  const [languages, setLanguages] = useState<string[]>([]);
  const [page, setPage] = useState(0);
  const [reload, setReload] = useState(0);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState('');
  const [busy, setBusy] = useState(false);
  const operation = useRef(false);
  const [actionError, setActionError] = useState('');
  const [showAdd, setShowAdd] = useState(false);
  const [url, setUrl] = useState('');
  const [inspection, setInspection] = useState<Inspection>();
  const [trustConfirmed, setTrustConfirmed] = useState(false);
  const [review, setReview] = useState<Stored>();
  const [confirm, setConfirm] = useState<Confirmation>();
  const [installConfirmed, setInstallConfirmed] = useState(false);
  const notify = useToast();

  useEffect(() => {
    const request = new AbortController();
    setLoading(true);
    setLoadError('');
    const query = new URLSearchParams();
    if (search.trim()) query.set('query', search.trim());
    if (language !== 'all') query.set('language', language);
    if (installation !== 'all') query.set('installed', installation);
    const timer = window.setTimeout(async () => {
      try {
        const response = await fetch(`${endpoint}?${query.toString()}`, { cache: 'no-store', signal: request.signal });
        if (request.signal.aborted) return;
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw await responseError(response, 'Could not load extension repositories.');
        const data = await response.json() as Snapshot;
        if (request.signal.aborted) return;
        setSnapshot(data);
        const availableLanguages = data.catalog.flatMap(entry => entry.languages).filter(Boolean);
        setLanguages(previous => Array.from(new Set(data.catalogLanguages ?? (search.trim() || language !== 'all' || installation !== 'all'
          ? [...previous, ...availableLanguages] : availableLanguages))).sort());
        setPage(0);
      } catch (reason) {
        if (!request.signal.aborted) setLoadError(reason instanceof Error ? reason.message : 'Could not load extension repositories.');
      } finally {
        if (!request.signal.aborted) setLoading(false);
      }
    }, search.trim() ? 250 : 0);
    return () => { request.abort(); window.clearTimeout(timer); };
  }, [search, language, installation, reload, onSignedOut]);

  function clearFilters() { setSearch(''); setLanguage('all'); setInstallation('all'); }
  function startAdd() {
    setUrl(''); setInspection(undefined); setTrustConfirmed(false); setActionError(''); setShowAdd(true);
  }
  function closeAdd() {
    if (operation.current) return;
    setShowAdd(false); setActionError('');
  }
  function openConfirmation(value: Confirmation) {
    setActionError(''); setInstallConfirmed(false); setConfirm(value);
  }
  function closeConfirmation() {
    if (operation.current) return;
    setConfirm(undefined); setActionError('');
  }
  async function perform(action: () => Promise<void>) {
    if (operation.current) return;
    operation.current = true; setBusy(true); setActionError('');
    try { await action(); }
    catch (reason) {
      const message = reason instanceof Error ? reason.message : 'Could not complete the extension operation.';
      setActionError(message);
    } finally { operation.current = false; setBusy(false); }
  }
  async function write(path: string, method: 'POST' | 'DELETE', body?: object) {
    const response = await csrfFetch(path, { method, ...(body ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {}) });
    if (response.status === 401) { onSignedOut(); throw new Error('Sign in to manage extensions.'); }
    if (!response.ok) throw await responseError(response, 'Could not complete the requested extension operation.');
    return response;
  }
  function inspectRepository(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!snapshot?.enabled || !url.trim() || operation.current) return;
    setInspection(undefined); setTrustConfirmed(false);
    void perform(async () => {
      const response = await write(endpoint + '/repositories/inspect', 'POST', { url: url.trim() });
      setInspection(await response.json() as Inspection);
    });
  }
  function addRepository() {
    const verified = inspection;
    if (!snapshot?.enabled || !verified || !trustConfirmed) return;
    void perform(async () => {
      await write(endpoint + '/repositories', 'POST', { url: verified.url, signer: verified.signer });
      setShowAdd(false); setInspection(undefined); setTrustConfirmed(false); clearFilters(); setTab('catalog');
      setReload(value => value + 1);
      notify('success', 'Repository added. Review compatible packages in the catalog.');
    });
  }
  function refreshRepository(repository: Repository) {
    if (!snapshot?.enabled) return;
    void perform(async () => {
      try {
        await write(`${endpoint}/repositories/${encodeURIComponent(repository.id)}/refresh`, 'POST');
        notify('success', 'Repository refreshed.');
      } finally { setReload(value => value + 1); }
    });
  }
  function decideCatalogue(entry: Stored) {
    const consent = entry.catalogue;
    if (!consent || !snapshot?.enabled) return;
    void perform(async () => {
      await write(endpoint + '/catalogue-consent', 'POST', {
        packageName: entry.packageName, token: consent.token, action: consent.active ? 'revoke' : 'discover'
      });
      setReview(undefined);
      setReload(value => value + 1);
      notify('success', consent.active ? 'Source access revoked.' : 'Sources verified. Open Browse to select a source.');
    });
  }
  function applyConfirmation() {
    if (!snapshot?.enabled || !confirm) return;
    const action = confirm;
    if (action.kind === 'install' && (!snapshot.verificationAvailable || !installConfirmed || !action.entry.compatible)) return;
    void perform(async () => {
      if (action.kind === 'install') {
        const { repositoryId, packageName, versionCode, signer } = action.entry;
        await write(endpoint + '/install', 'POST', { repositoryId, packageName, versionCode, signer });
        setTab('installed');
        notify('success', action.entry.updateAvailable ? 'Verified package updated and stored.' : 'Verified package installed and stored.');
      } else if (action.kind === 'remove') {
        await write(`${endpoint}/repositories/${encodeURIComponent(action.repository.id)}`, 'DELETE');
        notify('success', 'Repository removed. Installed packages were preserved.');
      } else {
        await write(`${endpoint}/installed/${encodeURIComponent(action.entry.packageName)}`, 'DELETE');
        notify('success', 'Extension uninstalled.');
      }
      setConfirm(undefined); setReload(value => value + 1);
    });
  }

  if (!snapshot && loading) return <WorkspaceLoading>Loading extension repositories…</WorkspaceLoading>;
  const available = !!snapshot?.enabled && !busy;
  const byRepository = new Map(snapshot?.repositories.map(repository => [repository.id, repository]));
  const catalog = snapshot?.catalog ?? [];
  const pageCount = Math.max(1, Math.ceil(catalog.length / pageSize));
  const currentPage = Math.min(page, pageCount - 1);
  const visibleCatalog = catalog.slice(currentPage * pageSize, (currentPage + 1) * pageSize);
  const catalogTotal = snapshot?.catalogTotal ?? catalog.length;

  return <div className="grid min-w-0 gap-4">
    {loadError && <div className="surface flex flex-wrap items-center justify-between gap-3 p-4">
      <p role="alert" className="m-0 text-sm text-danger">{loadError}</p>
      <Button variant="secondary" icon={RefreshCw} onClick={() => setReload(value => value + 1)} disabled={loading}>Retry</Button>
    </div>}
    {snapshot && <>
      <section className="surface grid gap-3 p-4 sm:p-5" aria-labelledby="native-extension-status">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="grid min-w-0 gap-1">
            <div className="flex flex-wrap items-center gap-2">
              <SectionHeader id="native-extension-status" title="Native extension manager" />
              <span className="rounded-md border border-control bg-inset px-2 py-1 text-xs font-semibold text-warning">Experimental</span>
            </div>
            <p className="m-0 text-sm text-muted">Manage repositories and verified packages on this server. {snapshot.browseSources?.length ? 'Only reviewed sources are available for browsing.' : 'Built-in metadata browsing supports verified Keiyoushi MangaDex 1.6.8 and 1.6.9. APK execution is disabled.'}</p>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            {!snapshot.lockedOff && <Button disabled={busy || loading} onClick={() => void perform(async () => {
              await write(endpoint + '/settings', 'POST', { enabled: !snapshot.enabled });
              clearFilters(); setTab('catalog'); setReload(value => value + 1);
            })}>{snapshot.enabled ? 'Disable manager' : 'Enable manager'}</Button>}
            <Button icon={Plus} onClick={startAdd} disabled={!available}>Add repository</Button>
          </div>
        </div>
        <div className="grid gap-2 sm:grid-cols-3">
          <StatusCard label="Repository manager" value={snapshot.enabled ? 'Enabled' : 'Disabled'} positive={snapshot.enabled} icon={Server} />
          <StatusCard label="APK signature verification" value={snapshot.verificationAvailable ? 'Available' : 'Unavailable'}
            positive={snapshot.verificationAvailable} icon={ShieldCheck} />
          <StatusCard label="Extension runtime" value={snapshot.runtimeAvailable ? 'Limited' : 'Unavailable'} positive={snapshot.runtimeAvailable} icon={Package} />
        </div>
        {snapshot.status && <p className="m-0 text-sm text-muted" role="status">{snapshot.status}</p>}
        {!snapshot.verificationAvailable && <p className="m-0 flex items-start gap-2 text-sm text-warning">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />Package installation and updates are disabled until signature verification is available.
        </p>}
        {!snapshot.enabled && <p className="m-0 text-sm text-warning">{snapshot.lockedOff ? 'The server administrator has disabled repository management.' :
          'Enable the manager to inspect repositories. Disabling it keeps saved repositories and packages.'}</p>}
      </section>
      {snapshot.enabled && !!snapshot.browseSources?.length &&
        <ActionLink href="/browse" variant="secondary">Browse installed sources</ActionLink>}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <SegmentedControl label="Extension manager views" value={tab} options={tabs} onChange={setTab} />
        <span className="text-sm text-muted">{snapshot.repositories.length.toLocaleString()} {snapshot.repositories.length === 1 ? 'repository' : 'repositories'} ·
          {' '}{snapshot.installed.length.toLocaleString()} installed</span>
      </div>
      {actionError && !showAdd && !confirm && <p role="alert" className="m-0 text-sm text-danger">{actionError}</p>}
      {tab === 'catalog' && <section className="grid min-w-0 gap-3" aria-labelledby="extension-catalog-heading">
        <div className="surface grid gap-3 p-4">
          <SectionHeader id="extension-catalog-heading" title="Extension catalog" />
          <div className="flex flex-wrap items-end gap-3">
            <SearchField className="min-w-0 flex-[1_1_15rem]" aria-label="Search extensions" placeholder="Search extensions"
              value={search} onChange={event => setSearch(event.target.value)} maxLength={256} />
            <Select className="w-44 max-w-full" label="Language" value={language}
              options={[{ value: 'all', label: 'All languages' }, ...languages.filter(item => item !== 'all').map(value => ({ value, label: languageLabel(value) }))]}
              onChange={setLanguage} />
            <Select className="w-44 max-w-full" label="Installation status" value={installation} options={installOptions} onChange={setInstallation} />
            {(search || language !== 'all' || installation !== 'all') && <Button variant="ghost" onClick={clearFilters}>Clear filters</Button>}
          </div>
        </div>
        <p role="status" className="m-0 text-sm text-muted">{loading ? 'Loading catalog…' : `${catalogTotal.toLocaleString()} ${catalogTotal === 1 ? 'extension' : 'extensions'}`}</p>
        {!loading && snapshot.catalogTruncated && <p className="m-0 text-sm text-warning">Showing the first {catalog.length.toLocaleString()} results. Narrow your search or language filter to see more.</p>}
        {snapshot.repositories.length === 0 && <div className="surface grid gap-3 p-5">
          <SectionHeader title="No repositories yet" />
          <p className="m-0 text-sm text-muted">Add a repository you trust to view its extension catalog. No repositories are preconfigured.</p>
        </div>}
        {!loading && snapshot.repositories.length > 0 && catalog.length === 0 &&
          <div className="surface p-4 text-sm text-muted">No extensions match these filters. Try clearing filters or refreshing a repository.</div>}
        <ul className="m-0 grid list-none gap-2 p-0" role="list" aria-label="Available extensions">
          {visibleCatalog.map(entry => {
            const repository = byRepository.get(entry.repositoryId);
            const canInstall = available && !loading && !loadError && repository?.status === 'ready' && snapshot.verificationAvailable &&
              entry.compatible && (!entry.installed || entry.updateAvailable);
            return <li key={`${entry.repositoryId}:${entry.packageName}`} className="surface grid min-w-0 gap-3 p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid min-w-0 flex-[1_1_15rem] gap-1">
                  <strong className="flex items-center gap-3 text-base wrap-anywhere">
                    <ExtensionIcon key={repository?.refreshedAt} entry={entry} />
                    {entry.name}
                  </strong>
                  <code className="text-xs text-muted break-all">{entry.packageName}</code>
                  <span className="text-sm text-muted">Version {entry.versionName} · Library {entry.libraryVersion}{repository && ` · ${repository.name}`}</span>
                  <div className="flex flex-wrap items-center gap-2">
                    {entry.languages.map((item, index) => <span key={`${item}:${index}`} className="rounded-md border border-line bg-inset px-2 py-1 text-xs text-muted">{languageLabel(item)}</span>)}
                    {!entry.compatible && <span className="text-xs font-semibold text-warning">{entry.catalogOnly ? 'Catalog only · APK hosted on a different origin' : 'Incompatible library or conflicting installation'}</span>}
                    {repository?.status !== 'ready' && <span className="text-xs font-semibold text-warning">Refresh repository before installing</span>}
                    {entry.installed && <span className="text-xs font-semibold text-positive">Installed</span>}
                    {entry.updateAvailable && <span className="text-xs font-semibold text-accent-readable">Update available</span>}
                  </div>
                </div>
                <Button icon={entry.updateAvailable ? RefreshCw : Download} variant={entry.installed && !entry.updateAvailable ? 'secondary' : 'primary'}
                  disabled={!canInstall} onClick={() => openConfirmation({ kind: 'install', entry })}
                  aria-label={`${entry.updateAvailable ? 'Update' : entry.installed ? 'Installed' : 'Install'} ${entry.name}`}>
                  {entry.updateAvailable ? 'Update' : entry.installed ? 'Installed' : 'Install'}
                </Button>
              </div>
              <Sources sources={entry.sources} />
            </li>;
          })}
        </ul>
        {pageCount > 1 && <div className="surface flex flex-wrap items-center justify-between gap-3 p-3" aria-label="Catalog pages" role="group">
          <span className="text-sm text-muted">Page {currentPage + 1} of {pageCount}</span>
          <div className="action-row">
            <Button variant="secondary" disabled={loading || currentPage === 0} onClick={() => setPage(currentPage - 1)}>Previous</Button>
            <Button variant="secondary" disabled={loading || currentPage + 1 >= pageCount} onClick={() => setPage(currentPage + 1)}>Next</Button>
          </div>
        </div>}
      </section>}
      {tab === 'installed' && <section className="grid gap-3" aria-labelledby="installed-extensions-heading">
        <SectionHeader id="installed-extensions-heading" title="Installed extensions" />
        <p className="m-0 text-sm text-muted">Verified APKs are stored on the server. Their source code is not running, and they cannot read or download chapters yet.</p>
        {snapshot.installed.length === 0 && <div className="surface grid justify-items-start gap-3 p-4">
          <p className="m-0 text-sm text-muted">No installed packages.</p>
          <Button variant="secondary" onClick={() => setTab('catalog')}>Open catalog</Button>
        </div>}
        <ul className="m-0 grid list-none gap-2 p-0" role="list" aria-label="Installed packages">
          {snapshot.installed.map(entry => {
            const repository = byRepository.get(entry.repositoryId);
            return <li key={entry.packageName} className="surface grid min-w-0 gap-3 p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid min-w-0 flex-[1_1_15rem] gap-1">
                  <strong className="flex items-center gap-3 text-base wrap-anywhere">
                    <ExtensionIcon key={repository?.refreshedAt} entry={entry} />
                    {entry.name}
                  </strong>
                  <code className="text-xs text-muted break-all">{entry.packageName}</code>
                  <span className="text-sm text-muted">Version {entry.versionName} · {repository?.name ?? 'Original repository removed'}</span>
                  {entry.state === 'verified-stored-runtime-unavailable' ? <span className="text-sm font-semibold text-positive">Verified and stored</span>
                    : <span className="text-sm font-semibold text-warning">{entry.state === 'stored-artifact-missing' ? 'Stored APK missing' : 'Package state unavailable'}</span>}
                  <span className="text-xs text-muted">{snapshot.browseSources?.some(s => s.identity.package === entry.packageName)
                    ? 'Available in Browse' : entry.state !== 'verified-stored-runtime-unavailable' ? 'Browse requires an intact verified APK'
                    : entry.catalogue && !entry.catalogue.active ? 'Discovery requires your approval'
                    : 'No qualified Browse profile is available for this revision on this server. Signature verification alone does not enable execution.'}</span>
                </div>
                {entry.catalogue && <Button variant="secondary" disabled={!available}
                  onClick={() => entry.catalogue?.active ? decideCatalogue(entry) : setReview(entry)}>
                  {entry.catalogue.active ? 'Revoke discovery' : 'Review discovery'}
                </Button>}
                <Button variant="secondary" icon={Trash2} disabled={!available}
                  onClick={() => openConfirmation({ kind: 'uninstall', entry })} aria-label={`Uninstall ${entry.name}`}>Uninstall</Button>
              </div>
              <Detail label="Original repository" value={entry.repositoryUrl ?? repository?.url ?? 'Unavailable'} />
              <Signer signer={entry.signer} />
              <Detail label="Stored APK SHA-256" value={entry.sha256} />
              <Sources sources={entry.sources} />
            </li>;
          })}
        </ul>
        {snapshot.installed.length > 0 && <Button variant="secondary" className="justify-self-start" onClick={() => {
          setInstallation('true'); setSearch(''); setLanguage('all'); setTab('catalog');
        }}>Check catalog for updates</Button>}
      </section>}
      {tab === 'repositories' && <section className="grid gap-3" aria-labelledby="extension-repositories-heading">
        <SectionHeader id="extension-repositories-heading" title="Trusted repositories" />
        {snapshot.repositories.length === 0 && <div className="surface p-4 text-sm text-muted">No trusted repositories have been added.</div>}
        <ul className="m-0 grid list-none gap-2 p-0" role="list" aria-label="Trusted repositories">
          {snapshot.repositories.map(repository => <li key={repository.id} className="surface grid min-w-0 gap-3 p-4">
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div className="grid min-w-0 flex-[1_1_15rem] gap-1">
                <strong className="text-base wrap-anywhere">{repository.name}</strong>
                <code className="text-xs text-muted break-all">{repository.url}</code>
                <span className="text-sm text-muted">Last refreshed: {readableDate(repository.refreshedAt)}</span>
                {repository.status && <span className="text-sm text-muted">Status: {repository.status}</span>}
              </div>
              <div className="action-row">
                <Button variant="secondary" icon={RefreshCw} onClick={() => refreshRepository(repository)}
                  disabled={!available} aria-label={`Refresh ${repository.name}`}>Refresh</Button>
                <Button variant="secondary" icon={Trash2} onClick={() => openConfirmation({ kind: 'remove', repository })}
                  disabled={!available} aria-label={`Remove ${repository.name}`}>Remove</Button>
              </div>
            </div>
            <Signer signer={repository.signer} />
          </li>)}
        </ul>
      </section>}
    </>}
    {showAdd && <Modal title="Add extension repository" onClose={closeAdd}>
      <form className="grid gap-4" onSubmit={inspectRepository}>
        <p className="m-0 text-sm text-muted">Enter an HTTPS URL for a JSON or inline .pb repository index. The server will inspect its metadata before you can authorize its signer.</p>
        <label className="grid gap-1">Repository URL
          <input type="url" value={url} required maxLength={2048} disabled={busy} placeholder="https://example.org/repo/index.min.json"
            onChange={event => { setUrl(event.target.value); setInspection(undefined); setTrustConfirmed(false); setActionError(''); }} />
        </label>
        <Button type="submit" variant="secondary" icon={ShieldCheck} className="justify-self-start"
          disabled={busy || !url.trim() || !snapshot?.enabled}>{busy && !inspection ? 'Inspecting…' : 'Inspect repository'}</Button>
        {inspection && <FormGroup label="Review repository signer">
          <strong className="wrap-anywhere">{inspection.name}</strong>
          <code className="break-all text-xs text-muted">{inspection.url}</code>
          <span className="text-sm text-muted">{inspection.extensionCount.toLocaleString()} catalog extensions</span>
          <Signer signer={inspection.signer} />
          <p className="m-0 text-sm text-warning">Compare the fingerprint with a fingerprint from a trusted source. A matching signature does not guarantee safe extension code.</p>
          <label className="flex items-start gap-2 text-sm">
            <input type="checkbox" checked={trustConfirmed} disabled={busy} onChange={event => setTrustConfirmed(event.target.checked)} />
            <span>I have reviewed this fingerprint and trust this repository signer.</span>
          </label>
        </FormGroup>}
        {actionError && <p role="alert" className="m-0 text-sm text-danger">{actionError}</p>}
      </form>
      <ModalFooter>
        <Button variant="secondary" onClick={closeAdd} disabled={busy}>Cancel</Button>
        <Button icon={ShieldCheck} onClick={addRepository} disabled={busy || !inspection || !trustConfirmed || !snapshot?.enabled}>
          {busy && inspection ? 'Adding…' : 'Trust and add repository'}
        </Button>
      </ModalFooter>
    </Modal>}
    {review && <Modal title="Review source discovery" onClose={() => { if (!busy) setReview(undefined); }}>
      <div className="grid gap-3">
        <strong>{review.name} {review.versionName}</strong>
        <Detail label="Package" value={review.packageName} />
        <Signer signer={review.signer} />
        <Detail label="Stored APK SHA-256" value={review.sha256} />
        {review.catalogue?.entry && <>
          <Detail label="Entry point" value={review.catalogue.entry} />
          <Detail label="DEX SHA-256" value={review.catalogue.dex ?? ''} />
          <Detail label={`Inventory SHA-256 (${review.catalogue.count} classes)`} value={review.catalogue.inventoryHash ?? ''} />
        </>}
        {review.catalogue && <>
          <Detail label="Reviewed operations" value={review.catalogue.operations.join(', ')} />
          <Detail label="Possible requests after separate Browse approval" value={review.catalogue.destinations.join(' | ') || 'Offline only'} />
          {review.catalogue.destinations.some(route => route.startsWith('Search GET ')) &&
            <p className="m-0 text-sm">Search can send your query and selected filters to the listed search destination.</p>}
        </>}
        <p className="m-0 text-sm">Run this verified version in isolation to discover its sources and filters.
          No network access or Library changes are allowed. Browse asks separately before running a source.</p>
        <p className="m-0 text-sm text-muted">Approval survives restarts. Revoke it under Installed.
          Updating or uninstalling the package or disabling the manager clears approval.</p>
        {actionError && <p role="alert">{actionError}</p>}
      </div>
      <ModalFooter>
        <Button variant="secondary" disabled={busy} onClick={() => setReview(undefined)}>Cancel</Button>
        <Button disabled={!available} onClick={() => decideCatalogue(review)}>Allow offline discovery</Button>
      </ModalFooter>
    </Modal>}
    {confirm && <Modal title={confirm.kind === 'install' ? confirm.entry.updateAvailable ? 'Update extension' : 'Install extension'
      : confirm.kind === 'remove' ? 'Remove repository' : 'Uninstall extension'} onClose={closeConfirmation}>
      <div className="grid gap-3">
        {confirm.kind === 'install' ? <>
          <strong className="wrap-anywhere">{confirm.entry.name}</strong>
          <code className="break-all text-xs text-muted">{confirm.entry.packageName}</code>
          <p className="m-0 text-sm text-muted">Version {confirm.entry.versionName} · {byRepository.get(confirm.entry.repositoryId)?.name ?? 'Repository'}</p>
          {byRepository.get(confirm.entry.repositoryId)?.url && <code className="break-all text-xs text-muted">{byRepository.get(confirm.entry.repositoryId)?.url}</code>}
          <Signer signer={confirm.entry.signer} />
          <p className="m-0 text-sm">The server verifies and stores the signed APK without executing it. Browse requires separate approval before running a supported signed extension in isolation.</p>
          <label className="flex items-start gap-2 text-sm">
            <input type="checkbox" checked={installConfirmed} disabled={busy} onChange={event => setInstallConfirmed(event.target.checked)} />
            <span>I authorize this signed package and version from the displayed repository signer.</span>
          </label>
        </> : confirm.kind === 'remove' ? <>
          <strong className="wrap-anywhere">{confirm.repository.name}</strong>
          <code className="break-all text-xs text-muted">{confirm.repository.url}</code>
          <p className="m-0 text-sm">Remove this repository from the catalog? Already installed packages will be preserved.</p>
        </> : <>
          <strong className="wrap-anywhere">{confirm.entry.name}</strong>
          <code className="break-all text-xs text-muted">{confirm.entry.packageName}</code>
          <p className="m-0 text-sm">Remove this installed package from the server? Its repository will remain available. Your library is not affected.</p>
        </>}
        {actionError && <p role="alert" className="m-0 text-sm text-danger">{actionError}</p>}
      </div>
      <ModalFooter>
        <Button variant="secondary" disabled={busy} onClick={closeConfirmation}>Cancel</Button>
        <Button onClick={applyConfirmation} disabled={!available || (confirm.kind === 'install' && (!installConfirmed || !snapshot?.verificationAvailable || !confirm.entry.compatible))}>
          {busy ? 'Working…' : confirm.kind === 'install' ? confirm.entry.updateAvailable ? 'Verify and update' : 'Verify and install'
            : confirm.kind === 'remove' ? 'Remove repository' : 'Uninstall extension'}
        </Button>
      </ModalFooter>
    </Modal>}
  </div>;
}
