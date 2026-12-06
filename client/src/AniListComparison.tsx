import { Bookmark, Check, ChevronLeft, ChevronRight } from 'lucide-react';
import { useState } from 'react';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { formatSize, isReadableArchive, ROOTS_URL } from './library';
import { Select } from './Select';
import { coverForMatch, SeriesCoverPicker, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps } from './SeriesCoverPicker';
import { MetadataDescription, MetadataStatus, useSeriesDetails } from './SeriesInfo';
import type { Metadata } from './SeriesInfo';
import { Button, Modal, ModalFooter } from './ui';
import { useArchiveEvidence } from './useArchiveEvidence';

export type ComparisonFile = {
  id: string;
  relativePath: string;
  extension: string;
  size: number;
  modifiedAt: string;
  hasCover: boolean;
  volume: string | null;
  chapter: string | null;
  filenameEvidence?: { title: string; alternateTitle: string | null; creator: string | null } | null;
};

export type CandidateNavigation = { index: number; count: number; onNavigate: (index: number) => void };

export function AniListCandidatePager({ index, count, onNavigate, disabled = false }: CandidateNavigation & { disabled?: boolean }) {
  if (count < 2) return null;
  return <div role="group" aria-label="Metadata match navigation" className="me-auto inline-flex items-center gap-1.5">
    <Button variant="secondary" icon={ChevronLeft} className="size-11 px-0 py-0" aria-label="Previous match" title="Previous match"
      disabled={disabled || index === 0} onClick={() => onNavigate(index - 1)} />
    <span role="status" className="px-1 text-sm whitespace-nowrap text-muted tabular-nums">{index + 1} of {count}</span>
    <Button variant="secondary" icon={ChevronRight} className="size-11 px-0 py-0" aria-label="Next match" title="Next match"
      disabled={disabled || index === count - 1} onClick={() => onNavigate(index + 1)} />
  </div>;
}

export function AniListComparison({ rootId, seriesKey, title, published, candidate, localFile, onSignedOut, onClose, onChange,
  stage, onConfirm, onSelectForLater, confirmLabel = 'Confirm match', navigation, ...draft }: CoverDraftProps & {
  rootId: string; seriesKey: string; title: string; published?: boolean; candidate: Metadata;
  localFile?: ComparisonFile; stage?: boolean; onChange: () => void; onSignedOut: () => void; onClose: () => void;
  onConfirm?: (cover?: CoverChoice) => void | Promise<void>; confirmLabel?: string; navigation?: CandidateNavigation;
  onSelectForLater?: (cover?: CoverChoice) => void;
}) {
  const [selectedId, setSelectedId] = useState('');
  const [selection, setSelection] = useState<{ fileId?: string; cover: CoverChoice }>();
  const [confirming, setConfirming] = useState(false);
  const inventory = useInventoryPage<ComparisonFile>(localFile ? '' : `${ROOTS_URL}/${rootId}/files`, '', onSignedOut,
    { seriesKey, view: published ? 'library' : 'all' });
  const { details, error } = useSeriesDetails({ rootId, seriesKey, version: '', onSignedOut, published });
  const releases = inventory.page?.items ?? [];
  const file = localFile ?? releases.find(item => item.id === selectedId) ?? releases.find(item => item.hasCover) ?? releases[0];
  const archiveFile = file && isReadableArchive(file.extension) ? file.id : undefined;
  const archive = useArchiveEvidence(rootId, archiveFile, onSignedOut, file?.modifiedAt);
  const detectedTitle = file?.filenameEvidence?.title;
  const localTitle = details?.metadata?.title ?? detectedTitle ?? title;
  const filenameFacts = [detectedTitle !== localTitle && detectedTitle, file?.filenameEvidence?.alternateTitle,
    file?.filenameEvidence?.creator].filter(Boolean);
  const localSelection = selection?.fileId === file?.id ? selection?.cover : undefined;
  const chosenCover = coverForMatch(localSelection, candidate.providerId, candidate.sourceKey) ??
    coverForMatch(draft.coverDraft, candidate.providerId, candidate.sourceKey);
  const source = candidate.sourceLabel ?? (candidate.providerId ? 'AniList' : 'Local metadata');

  async function confirm() {
    if (!onConfirm || confirming) return;
    setConfirming(true);
    try {
      await onConfirm(chosenCover);
    } finally {
      setConfirming(false);
    }
  }

  return <Modal title="Compare metadata" wide onClose={() => { if (!confirming) onClose(); }} headerClassName="border-b border-line pb-3">
    <div className="grid min-w-0 gap-4">
      {releases.length > 1 && file && <Select label="Local release" value={file.id} onChange={setSelectedId}
        options={releases.map(item => ({ value: item.id, label: item.relativePath }))} />}
      {inventory.page && <PageControls label="Local release pages" offset={inventory.offset} count={releases.length}
        total={inventory.page.total} onChange={inventory.setOffset} />}
      {!localFile && !inventory.page && !inventory.error && <p role="status" className="m-0 text-sm text-muted">Loading local releases…</p>}
      {inventory.error && <div className="action-row">
        <span role="alert" className="text-sm text-danger">Could not load local releases.</span>
        <Button variant="secondary" size="compact" onClick={inventory.retry}>Retry</Button>
      </div>}
      <SeriesCoverPicker key={file?.id} {...draft} url={seriesCoverUrl(rootId, seriesKey)} title={localTitle} candidate={candidate}
        published={published} stage={stage || !!onConfirm} fileId={file?.id} onSignedOut={onSignedOut} onSaved={onChange}
        onSelectionChange={cover => setSelection(cover ? { fileId: file?.id, cover } : undefined)} />
      <div className="grid gap-4 sm:grid-cols-2 sm:gap-5">
        <section aria-label="Local release evidence" className="grid min-w-0 content-start gap-3 wrap-anywhere">
          <h3 className="m-0 font-semibold">Local release evidence</h3>
          {file && <div className="grid gap-1 text-sm">
            <code>{file.relativePath}</code>
            <p className="m-0 text-muted">{[
              file.extension.toUpperCase(), formatSize(file.size), file.volume && `Vol. ${file.volume}`, file.chapter && `Ch. ${file.chapter}`,
            ].filter(Boolean).join(' · ')}</p>
            {filenameFacts.length > 0 && <p className="m-0 text-muted">Detected from filename · {filenameFacts.join(' · ')}</p>}
          </div>}
          {file && <section aria-label="ComicInfo" className="grid gap-1.5 border-t border-line pt-3 text-sm">
            <h4 className="m-0 font-semibold">ComicInfo</h4>
            {archive?.comicInfo.length ? <dl className="m-0 grid gap-1">
              {archive.comicInfo.map(({ label, value }) => <div key={label} className="flex flex-wrap gap-x-2">
                <dt className="font-semibold">{label}</dt><dd className="m-0 text-muted">{value}</dd>
              </div>)}
            </dl> : <p className="m-0 text-muted" role="status">
              {archiveFile && archive === undefined ? 'Loading archive details…' :
                archive ? 'No ComicInfo fields found.' : 'ComicInfo unavailable.'}
            </p>}
          </section>}
          {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
          {details?.metadata && <section aria-label="Saved series metadata" className="grid gap-2 border-t border-line pt-3">
            <h4 className="m-0 font-semibold">Saved series metadata</h4>
            <PublicationCounts metadata={details.metadata} />
            <MetadataDescription metadata={details.metadata} layout="preview" />
          </section>}
        </section>
        <section aria-label={source} className="grid min-w-0 content-start gap-3">
          <h3 className="m-0 font-semibold">{source}</h3>
          <p className="m-0 font-semibold wrap-anywhere">{candidate.title}</p>
          <PublicationCounts metadata={candidate} />
          <MetadataDescription key={candidate.sourceKey ?? candidate.providerId} metadata={candidate} layout="preview" />
        </section>
      </div>
    </div>
    <ModalFooter>
      {navigation && <AniListCandidatePager {...navigation} disabled={confirming} />}
      {onSelectForLater && <Button variant="secondary" icon={Bookmark} disabled={confirming}
        onClick={() => onSelectForLater(chosenCover)}>Select for later</Button>}
      {onConfirm && <Button icon={Check} disabled={confirming} aria-busy={confirming} onClick={() => void confirm()}>
        {confirming ? 'Confirming…' : confirmLabel}
      </Button>}
    </ModalFooter>
  </Modal>;
}

function PublicationCounts({ metadata }: { metadata: Metadata }) {
  const counts = [
    metadata.totalChapters && `${metadata.totalChapters.toLocaleString()} chapters`,
    metadata.totalVolumes && `${metadata.totalVolumes.toLocaleString()} volumes`,
  ].filter(Boolean);
  return <div className="grid gap-1">
    <MetadataStatus metadata={metadata} />
    {counts.length > 0 && <p className="m-0 text-sm text-muted">{counts.join(' · ')}</p>}
  </div>;
}
