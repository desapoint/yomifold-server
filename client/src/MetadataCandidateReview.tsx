import { Bookmark, Check } from 'lucide-react';
import { useState } from 'react';
import { MetadataCandidatePager, MetadataComparison } from './MetadataComparison';
import type { ComponentProps } from 'react';
import type { CoverChoice } from './SeriesCoverPicker';
import { SeriesMetadataDialog } from './SeriesInfo';
import type { Metadata } from './SeriesInfo';
import { Button } from './ui';

export type CandidateReview = { index: number; view: 'details' | 'compare' };

export function MetadataCandidateReview({ matches, review, onClose, onConfirm, canConfirm, onSelectForLater, confirmLabel = 'Confirm match',
  reviewedFileCount, ...comparison }: Omit<ComponentProps<typeof MetadataComparison>, 'candidate' | 'navigation' | 'onConfirm' | 'onSelectForLater'> & {
  matches: Metadata[]; review: CandidateReview; reviewedFileCount?: number;
  onConfirm?: (candidate: Metadata, cover?: CoverChoice) => void | Promise<void>;
  canConfirm?: (candidate: Metadata) => boolean;
  onSelectForLater?: (candidate: Metadata, cover?: CoverChoice) => void;
}) {
  const [index, setIndex] = useState(review.index);
  const [comparing, setComparing] = useState(review.view === 'compare');
  const [confirming, setConfirming] = useState(false);
  const candidate = matches[index];
  if (!candidate) return null;
  const navigation = { index, count: matches.length, onNavigate: setIndex };
  const confirmMatch = !canConfirm || canConfirm(candidate) ? onConfirm : undefined;
  const deferMatch = onSelectForLater ? (cover?: CoverChoice) => {
    onSelectForLater(candidate, cover);
    onClose();
  } : undefined;

  const confirmDetails = async () => {
    if (!confirmMatch || confirming) return;
    setConfirming(true);
    try {
      await confirmMatch(candidate);
    } finally {
      setConfirming(false);
    }
  };

  return <>
    {review.view === 'details' && <SeriesMetadataDialog metadata={candidate} onClose={() => { if (!confirming) onClose(); }}
      reviewActions={<>
        <MetadataCandidatePager {...navigation} disabled={confirming} />
        {reviewedFileCount !== undefined && <p className="m-0 text-end text-sm text-muted">
          Confirmation applies to {reviewedFileCount.toLocaleString()} reviewed {reviewedFileCount === 1 ? 'file' : 'files'}.
        </p>}
        <Button variant="secondary" disabled={confirming} onClick={() => setComparing(true)}>Compare</Button>
        {deferMatch && <Button variant="secondary" icon={Bookmark} disabled={confirming}
          onClick={() => deferMatch()}>Select for later</Button>}
        {confirmMatch && <Button icon={Check} disabled={confirming} aria-busy={confirming} onClick={() => void confirmDetails()}>
          {confirming ? 'Confirming…' : confirmLabel}
        </Button>}
      </>} />}
    {comparing && <MetadataComparison {...comparison} candidate={candidate} navigation={navigation} confirmLabel={confirmLabel}
      onClose={review.view === 'details' ? () => setComparing(false) : onClose}
      onSelectForLater={deferMatch}
      onConfirm={confirmMatch ? cover => confirmMatch(candidate, cover) : undefined} />}
  </>;
}
