import { ChevronLeft, ChevronRight } from 'lucide-react';
import { useState } from 'react';
import { Button, Modal, ModalFooter } from './ui';

export function PagePickerDialog({ title, pageCount, initialPage, pageAt, chooseLabel, onChoose, onClose }: {
  title: string; pageCount: number; initialPage: number;
  pageAt: (page: number) => { url: string; detail?: string } | undefined;
  chooseLabel: string; onChoose: (page: number) => void; onClose: () => void;
}) {
  const [page, setPage] = useState(Math.min(Math.max(initialPage, 1), pageCount));
  const [jump, setJump] = useState(String(page));
  const [failedUrl, setFailedUrl] = useState('');
  const current = pageAt(page);
  const start = Math.max(1, Math.min(page - 2, pageCount - 4));
  const nearby = Array.from({ length: Math.min(5, pageCount) }, (_, index) => start + index);

  function show(value: number) {
    setPage(value);
    setJump(String(value));
    setFailedUrl('');
  }

  return <Modal title={title} wide onClose={onClose}>
    <div className="grid min-w-0 gap-3">
      <div className="action-row justify-between">
        <nav className="action-row" aria-label="Page preview navigation">
          <Button variant="secondary" icon={ChevronLeft} aria-label="Previous page" disabled={page <= 1} onClick={() => show(page - 1)} />
          <strong aria-live="polite" className="text-sm tabular-nums">Page {page} of {pageCount}</strong>
          <Button variant="secondary" icon={ChevronRight} aria-label="Next page" disabled={page >= pageCount} onClick={() => show(page + 1)} />
        </nav>
        <form className="action-row" onSubmit={event => { event.preventDefault(); show(Number(jump)); }}>
          <input aria-label="Go to page number" className="w-24" type="number" inputMode="numeric" min={1} max={pageCount}
            value={jump} required onChange={event => setJump(event.target.value)} />
          <Button variant="secondary" type="submit">Go to page</Button>
        </form>
      </div>
      <figure className="m-0 grid min-h-48 justify-items-center gap-2 rounded-lg border border-line bg-inset p-2">
        {current && current.url !== failedUrl ? <img key={current.url} alt={`Page ${page} preview`}
          src={current.url} className="max-h-[48dvh] max-w-full rounded object-contain"
          onError={() => setFailedUrl(current.url)} /> : <p role="status" className="self-center text-sm text-muted">Page preview unavailable.</p>}
        {current?.detail && <figcaption className="text-center text-sm text-muted wrap-anywhere">{current.detail}</figcaption>}
      </figure>
      {nearby.length > 1 && <div className="grid grid-cols-5 gap-1 sm:gap-2" aria-label="Nearby pages" role="group">
        {nearby.map(number => {
          const entry = pageAt(number);
          return <button key={number} aria-label={`Preview page ${number}`} type="button" aria-pressed={number === page}
            className="grid min-w-0 cursor-pointer justify-items-center gap-1 rounded-md border border-line bg-inset p-1 text-xs tabular-nums hover:border-accent aria-pressed:border-accent aria-pressed:bg-accent/15"
            onClick={() => show(number)}>
            {entry && <img src={entry.url} alt="" loading="lazy" className="h-14 max-w-full rounded object-contain sm:h-20" />}
            {number}
          </button>;
        })}
      </div>}
    </div>
    <ModalFooter>
      <Button variant="secondary" onClick={onClose}>Cancel</Button>
      <Button disabled={!current || current.url === failedUrl} onClick={() => onChoose(page)}>{chooseLabel}</Button>
    </ModalFooter>
  </Modal>;
}
