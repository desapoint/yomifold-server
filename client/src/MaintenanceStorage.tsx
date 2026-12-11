import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { formatSize } from './library';
import { Button, SectionHeader } from './ui';
import { useToast } from './Toast';

type Storage = {
  keepDays: number;
  upgradeBackups: { count: number; bytes: number };
  maintenanceBackups: { count: number; bytes: number };
  stagingDirectories: number;
  stagingBytes: number;
  lastPayloadCleanup: { removedFiles: number; removedBytes: number; completedAt: string } | null;
};

export function MaintenanceStorage({ onSignedOut }: { onSignedOut: () => void }) {
  const [storage, setStorage] = useState<Storage | null>(null);
  const [days, setDays] = useState('0');
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const notify = useToast();
  async function load(save = false) {
    setPending(true);
    setFailed(false);
    try {
      const response = await fetch('/api/maintenance/' + (save ? 'backup-retention' : 'storage'), save ? {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ keepDays: Number(days) }),
      } : undefined);
      if (response.status === 401) { onSignedOut(); return; }
      if (!response.ok) throw new Error('Could not read or save maintenance storage.');
      const report = await response.json() as Storage;
      setStorage(report);
      setDays(String(report.keepDays));
      if (save) notify('success', 'Retention policy saved. It will apply after successful server startup.');
    } catch (reason) {
      setFailed(true);
      notify('error', reason instanceof Error ? reason.message : 'Storage maintenance failed.');
    } finally { setPending(false); }
  }
  useEffect(() => { void load(); }, []);
  const valid = /^\d+$/.test(days) && Number(days) >= 0 && Number(days) <= 3650;
  return <section className="surface grid gap-3 p-4" aria-labelledby="maintenance-storage">
    <SectionHeader id="maintenance-storage" title="Update storage" />
    {storage ? <>
      <dl className="grid grid-cols-2 gap-2 text-sm">
        <dt>Upgrade backups ({storage.upgradeBackups.count})</dt><dd className="m-0 text-end">{formatSize(storage.upgradeBackups.bytes)}</dd>
        <dt>Maintenance backups ({storage.maintenanceBackups.count})</dt><dd className="m-0 text-end">{formatSize(storage.maintenanceBackups.bytes)}</dd>
        <dt>Retained update staging ({storage.stagingDirectories})</dt><dd className="m-0 text-end">{formatSize(storage.stagingBytes)}</dd>
        {storage.lastPayloadCleanup && <><dt>Last obsolete payload removal ({storage.lastPayloadCleanup.removedFiles} files)</dt>
          <dd className="m-0 text-end">{formatSize(storage.lastPayloadCleanup.removedBytes)}</dd></>}
      </dl>
      <p className="m-0 text-sm text-muted">Keep upgrade backups for a number of days (0 keeps everything). The most recent upgrade backup and all reset backups are kept. Applies at successful startup.</p>
      <div className="action-row items-end">
        <label className="grid gap-1">Retention days
          <input type="number" min={0} max={3650} step={1} value={days} disabled={pending}
            onChange={event => setDays(event.target.value)} className="min-w-0" />
        </label>
        <Button disabled={pending || !valid || Number(days) === storage.keepDays} onClick={() => void load(true)}>Save retention</Button>
      </div>
    </> : <p role="status" className="m-0 text-sm text-muted">{failed ? 'Storage information unavailable.' : 'Loading storage information…'}</p>}
    <Button variant="secondary" className="justify-self-start" disabled={pending} onClick={() => void load()}>Refresh storage</Button>
  </section>;
}
