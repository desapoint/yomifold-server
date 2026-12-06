import { Download, ExternalLink, FileText, RefreshCw } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import Markdown from 'markdown-to-jsx';
import { getCsrfToken } from './api';
import { Select } from './Select';
import { usePersistentToast, useToast } from './Toast';
import { ActionLink, Button, Modal, ModalFooter, SectionHeader } from './ui';

const url = '/api/updates';
const installedUpdate = 'manga-organizer:installed-update';
const channels = [
  { value: 'stable', label: 'Stable releases' },
  { value: 'prerelease', label: 'Include prereleases' },
] as const;
type Channel = typeof channels[number]['value'];
type Configuration = { channel: Channel; version: string; method: 'installer' | 'portable' | 'container'; canInstall: boolean; lastFailedTag?: string };
type AvailableUpdate = { tag: string; title: string; url: string; prerelease: boolean; image: string | null;
  changelog?: string; hasChangelogAsset?: boolean };
type Result = { configuration: Configuration; channelHasReleases: boolean; available: AvailableUpdate | null };

function releaseNoteHref(href: string | undefined, base: string) {
  if (!href) return undefined;
  try {
    const link = new URL(href, base);
    return link.protocol === 'https:' || link.protocol === 'http:' ? link.href : undefined;
  } catch {
    return undefined;
  }
}

function UpdateReview({ update, installed, onClose, onInstall, onSignedOut }: {
  update: AvailableUpdate; installed: string; onClose: () => void; onInstall?: () => void; onSignedOut: () => void;
}) {
  const [changelog, setChangelog] = useState(update.changelog);
  const [loading, setLoading] = useState(Boolean(update.hasChangelogAsset));
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!update.hasChangelogAsset) return;
    const request = new AbortController();
    async function load() {
      const response = await fetch(`${url}/changelog?tag=${encodeURIComponent(update.tag)}`, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const text = await response.text();
      if (!request.signal.aborted) setChangelog(text);
    }
    void load().catch(() => { if (!request.signal.aborted) setFailed(true); })
      .finally(() => { if (!request.signal.aborted) setLoading(false); });
    return () => request.abort();
  }, [update.tag, update.hasChangelogAsset, onSignedOut]);

  return <Modal title={`Changelog · ${update.tag}`} wide onClose={onClose}>
    <p className="m-0 text-sm text-muted">Installed version {installed}</p>
    {loading && <p role="status" className="text-sm text-muted">Loading the full changelog…</p>}
    {failed && <p role="alert" className="text-sm text-danger">Could not load the full changelog. Open the release on GitHub for the complete notes.</p>}
    {changelog?.trim() ? <article aria-label="Release notes"
      className="min-w-0 wrap-anywhere [&_a]:text-accent-readable [&_a]:underline [&_pre]:overflow-auto [&_pre]:rounded-lg [&_pre]:bg-inset [&_pre]:p-3 [&_table]:block [&_table]:overflow-auto">
      <Markdown options={{ disableParsingRawHTML: true, overrides: {
        img: ({ alt }: { alt?: string }) => alt ? <span>{alt}</span> : null,
        a: ({ href, children }: { href?: string; children?: ReactNode }) =>
          <a href={releaseNoteHref(href, update.url)} target="_blank" rel="noreferrer">{children}</a>,
      } }}>{changelog}</Markdown>
    </article> : !loading && <p className="text-sm text-muted">This release has no written notes.</p>}
    <ModalFooter>
      <ActionLink variant="secondary" icon={ExternalLink} href={update.url} target="_blank" rel="noreferrer">Open on GitHub</ActionLink>
      {onInstall && <Button icon={Download} disabled={loading} onClick={onInstall}>Install and restart</Button>}
    </ModalFooter>
  </Modal>;
}

export function ContainerUpdateNotice() {
  const notify = useToast();
  const lastTag = useRef('');
  useEffect(() => {
    const request = new AbortController();
    let timer: number | undefined;
    async function start() {
      const settings = await fetch(url, { signal: request.signal });
      if (!settings.ok || (await settings.json() as Configuration).method !== 'container' || request.signal.aborted) return;
      timer = window.setInterval(() => void check().catch(() => {}), 60 * 60 * 1000);
      await check();
    }
    async function check() {
      const response = await fetch(url + '/check', { signal: request.signal });
      if (!response.ok) return;
      const result = await response.json() as Result;
      if (!request.signal.aborted && result.available && result.available.tag !== lastTag.current) {
        lastTag.current = result.available.tag;
        notify('info', `Yomifold Server ${result.available.tag} is available for this container.`,
          { href: '/tools/maintenance', label: 'Open software updates' });
      }
    }
    void start().catch(() => {});
    return () => {
      request.abort();
      window.clearInterval(timer);
    };
  }, [notify]);
  return null;
}

export function SoftwareUpdates({ onSignedOut }: { onSignedOut: () => void }) {
  const [configuration, setConfiguration] = useState<Configuration>();
  const [result, setResult] = useState<Result>();
  const [review, setReview] = useState(false);
  const [loadError, setLoadError] = useState(false);
  const [loadAttempt, setLoadAttempt] = useState(0);
  const [activity, setActivity] = useState<'saving' | 'checking' | 'installing' | 'restarting'>();
  const updateRequest = useRef<AbortController>(null);
  const notify = useToast();
  const failedTag = configuration?.lastFailedTag;
  usePersistentToast('windows-update-failure', 'error', failedTag
    ? `Windows setup could not install ${failedTag}. The previous server is running.`
    : configuration ? null : undefined, !activity);

  useEffect(() => () => updateRequest.current?.abort(), []);

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const settings = await response.json() as Configuration;
      if (!request.signal.aborted) {
        setConfiguration(settings);
        setLoadError(false);
        if (sessionStorage.getItem(installedUpdate) === settings.version) {
          sessionStorage.removeItem(installedUpdate);
          notify('success', `Yomifold Server ${settings.version} is ready.`);
        }
      }
    }
    void load().catch(() => {
      if (!request.signal.aborted) {
        setLoadError(true);
        notify('error', 'Could not load the update settings.');
      }
    });
    return () => request.abort();
  }, [loadAttempt, notify, onSignedOut]);

  async function saveChannel(channel: Channel) {
    if (!configuration) return;
    setActivity('saving');
    try {
      const response = await fetch(url + '/channel', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ channel }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      setConfiguration({ ...configuration, channel });
      setResult(undefined);
      notify('success', 'Update channel saved.');
    } catch {
      notify('error', 'Could not save the update channel.');
    } finally {
      setActivity(undefined);
    }
  }

  async function check() {
    setActivity('checking');
    try {
      const response = await fetch(url + '/check');
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const update = await response.json() as Result;
      setConfiguration(update.configuration);
      setResult(update);
    } catch {
      setResult(undefined);
      notify('error', 'Could not check GitHub Releases. Try again later.');
    } finally {
      setActivity(undefined);
    }
  }

  async function install() {
    const tag = result?.available?.tag;
    if (!tag) return;
    setReview(false);
    const request = new AbortController();
    updateRequest.current = request;
    setActivity('installing');
    try {
      const response = await fetch(url + '/install', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ tag }),
        signal: request.signal,
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const details = await response.json().catch(() => null);
        throw new Error(details?.message ?? 'Could not stage the update.');
      }
      setResult(undefined);
      setActivity('restarting');
      const version = tag.replace(/^v/, '');
      const deadline = Date.now() + 6 * 60_000;
      while (!request.signal.aborted && Date.now() < deadline) {
        await new Promise(resolve => window.setTimeout(resolve, 3_000));
        if (request.signal.aborted) return;
        const status = await fetch(url, { cache: 'no-store', signal: AbortSignal.any([request.signal, AbortSignal.timeout(5_000)]) })
          .catch(() => null);
        if (status?.status === 401) return onSignedOut();
        if (!status?.ok) continue;
        const installed = await status.json().catch(() => null) as Configuration | null;
        if (installed?.version === version) {
          sessionStorage.setItem(installedUpdate, version);
          window.location.reload();
          return;
        }
        if (installed?.lastFailedTag === tag) {
          setConfiguration(installed);
          return;
        }
      }
      if (!request.signal.aborted) throw new Error('Could not confirm that the updated server is ready. Check the server again in a moment.');
    } catch (failure) {
      if (!request.signal.aborted) notify('error', failure instanceof Error ? failure.message : 'Could not stage the update.');
    } finally {
      if (!request.signal.aborted) setActivity(undefined);
      updateRequest.current = null;
    }
  }

  const available = result?.available;
  return <section className="surface grid content-start gap-4 p-4 sm:p-5" aria-labelledby="software-updates">
    <SectionHeader id="software-updates" title="Software updates" />
    {configuration && <p className="m-0 text-sm text-muted">Installed version {configuration.version}</p>}
    <div className="flex flex-wrap items-end gap-2">
      <Select label="Update channel" className="w-56 max-w-full" options={channels} value={configuration?.channel ?? 'stable'}
        disabled={!configuration || !!activity} onChange={channel => void saveChannel(channel)} />
      <Button variant="secondary" icon={RefreshCw} disabled={(!configuration && !loadError) || !!activity} onClick={() => {
        if (configuration) void check();
        else {
          setLoadError(false);
          setLoadAttempt(attempt => attempt + 1);
        }
      }}>
        {loadError ? 'Retry loading update settings' : activity === 'checking' ? 'Checking…' : 'Check for updates'}
      </Button>
    </div>
    {activity === 'restarting' && <p role="status" className="m-0 text-sm text-muted">Installing update and waiting for the server to restart…</p>}
    {result && !available && <p role="status" className="m-0 text-sm text-muted">
      {result.channelHasReleases ? 'You’re up to date on this channel.' : 'No release is available for this build on the selected channel.'}
    </p>}
    {available && <div className="grid gap-2 rounded-lg border border-line bg-inset p-3">
      <p role="status" className="m-0 font-semibold">Update available · {available.tag}</p>
      {configuration?.method === 'container' && available.image && <>
        <p className="m-0 text-sm text-muted">Use this image in the Unraid container’s Repository field or Docker Compose’s image setting. Keep the existing configuration volume.</p>
        <code className="select-all text-sm wrap-anywhere">{available.image}</code>
      </>}
      {configuration?.method === 'installer' && !configuration.canInstall &&
        <p className="m-0 text-sm text-muted">Run the Windows installer on the server to update this installation.</p>}
      <div className="action-row">
        <Button variant={configuration?.canInstall ? 'primary' : 'secondary'} icon={FileText}
          disabled={!!activity} onClick={() => setReview(true)}>
          {activity === 'installing' ? 'Downloading and verifying…' : configuration?.canInstall ? 'Review update' : 'View changelog'}
        </Button>
      </div>
    </div>}
    {review && available && configuration && <UpdateReview key={available.tag} update={available} installed={configuration.version}
      onClose={() => setReview(false)} onInstall={configuration.canInstall ? () => void install() : undefined} onSignedOut={onSignedOut} />}
  </section>;
}
