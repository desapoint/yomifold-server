import { useEffect, useState } from 'react';
import { csrfFetch } from './api';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter, SectionHeader } from './ui';

const tokenUrl = '/api/yomi/reader-token';

export function ReaderAccessSettings({ onSignedOut }: { onSignedOut: () => void }) {
  const [configured, setConfigured] = useState<boolean>();
  const [token, setToken] = useState('');
  const [busy, setBusy] = useState(false);
  const [confirm, setConfirm] = useState(false);
  const notify = useToast();

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(tokenUrl, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const status = await response.json() as { configured: boolean };
      if (!request.signal.aborted) setConfigured(status.configured);
    }
    void load().catch(() => { if (!request.signal.aborted) notify('error', 'Could not load Mihon reading access.'); });
    return () => request.abort();
  }, [notify, onSignedOut]);

  async function update(method: 'POST' | 'DELETE') {
    setBusy(true);
    try {
      const response = await csrfFetch(tokenUrl, { method });
      if (response.status === 401) return onSignedOut();
      if (response.status === 409) {
        setConfigured(true);
        setToken('');
        notify('info', 'A Mihon reader token is already configured.');
        return;
      }
      if (!response.ok) throw new Error();
      if (method === 'POST') {
        setToken((await response.json() as { token: string }).token);
        setConfigured(true);
      } else {
        setToken('');
        setConfigured(false);
        setConfirm(false);
        notify('success', 'Mihon reader token revoked.');
      }
    } catch {
      notify('error', method === 'POST' ? 'Could not create a Mihon reader token.' : 'Could not revoke the Mihon reader token.');
    } finally {
      setBusy(false);
    }
  }

  return <section className="surface grid content-start gap-3 p-4 sm:p-5" aria-labelledby="mihon-access-heading">
    <SectionHeader id="mihon-access-heading" title="Mihon reading access" />
    <p className="m-0 text-sm text-muted">Use a read-only token to connect the Yomi Server extension in Mihon.</p>
    {token && <label className="grid min-w-0 gap-1 text-sm">
      Reader token. Copy it now to use it in Mihon.
      <input aria-label="Reader token" value={token} readOnly className="min-w-0 font-mono" onFocus={event => event.target.select()} />
    </label>}
    {configured
      ? <Button variant="secondary" className="justify-self-start" onClick={() => setConfirm(true)} disabled={busy}>Revoke token</Button>
      : <Button className="justify-self-start" onClick={() => void update('POST')} disabled={busy || configured === undefined}>Create token</Button>}
    {confirm && <Modal title="Revoke Mihon reader token" onClose={() => { if (!busy) setConfirm(false); }}>
      <p className="text-sm text-muted">Mihon connections using this token will need a new one.</p>
      <ModalFooter>
        <Button variant="secondary" onClick={() => setConfirm(false)} disabled={busy}>Cancel</Button>
        <Button onClick={() => void update('DELETE')} disabled={busy}>Revoke token</Button>
      </ModalFooter>
    </Modal>}
  </section>;
}
