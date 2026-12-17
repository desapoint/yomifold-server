import { useState } from 'react';
import { useToast } from './Toast';
import { FileUpload } from './FileUpload';
import { csrfFetch } from './api';
import { SeriesCoverPicker } from './SeriesCoverPicker';
import type { CoverPickerProps } from './SeriesCoverPicker';
import { Button, ModalFooter } from './ui';

const maxImageMiB = 64;
const maxImageBytes = maxImageMiB * 1024 * 1024;

export function SeriesCoverEditor({ allowUpload = true, pinActions = false, ...props }: CoverPickerProps & { allowUpload?: boolean; pinActions?: boolean }) {
  const { url, published, onSaved, onSignedOut } = props;
  const [revision, setRevision] = useState(() => Date.now());
  const [files, setFiles] = useState<File[]>([]);
  const file = files[0];
  const oversized = !!file && file.size > maxImageBytes;
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const scope = '?published=' + String(!!published);

  async function uploadCover(image: File) {
    setBusy(true);
    try {
      const response = await csrfFetch(url + '/cover-upload' + scope, { method: 'PUT', body: image });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not save the series cover. Reload the cover options and try again.');
      }
      setFiles([]);
      setRevision(value => value + 1);
      notify('success', 'Series cover saved.');
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save the series cover.');
    } finally {
      setBusy(false);
    }
  }

  const uploadAction = <Button variant="secondary" disabled={busy || !file || oversized}
    onClick={() => { if (file) void uploadCover(file); }}>{busy ? 'Uploading…' : 'Upload and use cover'}</Button>;

  return <div className="grid gap-3 py-2">
    <SeriesCoverPicker key={revision} {...props} pinActions={pinActions} />
    {allowUpload && <div className="grid gap-2 border-t border-line pt-3">
      <FileUpload key={revision} label="Upload a cover" accept="image/jpeg,image/png,image/webp" hint={`JPEG, PNG or WebP up to ${maxImageMiB} MiB`}
        disabled={busy} files={files} aria-invalid={oversized || undefined} onFilesChange={setFiles} />
      {pinActions ? <ModalFooter>{uploadAction}</ModalFooter> : <div className="action-row">{uploadAction}</div>}
      {oversized && <p role="alert" className="m-0 text-sm text-danger">Choose an image up to {maxImageMiB} MiB.</p>}
    </div>}
  </div>;
}
