import { metadataProviderRoutes } from './api';
import { BookOpen } from 'lucide-react';
import { useState } from 'react';
import type { ReactNode } from 'react';
import { ROOTS_URL } from './library';
import { Modal } from './ui';

type CoverProps = { rootId: string; revision: string; className?: string; priority?: boolean };
type SeriesCoverProps = CoverProps & {
  seriesKey: string; available: boolean; localOnly?: boolean; highResolution?: boolean; candidateId?: string; gridThumbnail?: boolean;
};
type FileCoverProps = CoverProps & { fileId: string; available: boolean; seriesCoverKey: string | null };
const enlargedCover = 'rounded-lg [&_img]:max-h-[70dvh] [&_img]:object-contain';

function CoverZoomButton({ label, disabled, onClick, children }: {
  label: string; disabled?: boolean; onClick: () => void; children: ReactNode;
}) {
  return <button type="button" aria-label={label} disabled={disabled} onClick={onClick}
    className="group block min-w-0 shrink-0 cursor-pointer rounded-md border-0 bg-transparent p-0 disabled:cursor-default">{children}</button>;
}

export function SeriesCoverPreview({ title, ...artwork }: SeriesCoverProps & { title: string }) {
  const [open, setOpen] = useState(false);
  const image = <SeriesCover {...artwork} />;
  return artwork.available ? <>
    <CoverZoomButton label={`Enlarge cover for ${title}`} onClick={() => setOpen(true)}>{image}</CoverZoomButton>
    {open && <SeriesCoverDialog title={title} wide {...artwork} onClose={() => setOpen(false)} />}
  </> : image;
}

export function FileCoverPreview({ title, ...artwork }: FileCoverProps & { title: string }) {
  const [open, setOpen] = useState(false);
  const image = <FileCover {...artwork} />;
  return artwork.available || artwork.seriesCoverKey ? <>
    <CoverZoomButton label={`Enlarge cover for ${title}`} onClick={() => setOpen(true)}>{image}</CoverZoomButton>
    {open && <FileCoverDialog title={title} {...artwork} onClose={() => setOpen(false)} />}
  </> : image;
}

export function SeriesCover({ seriesKey, candidateId, ...props }: SeriesCoverProps) {
  const path = `series/${seriesKey}`;
  return <Cover {...props} path={path} candidatePath={candidateId ? `${path}/cover-options/${candidateId}` : undefined} />;
}

export function SeriesCoverDialog({ title, onClose, wide, ...artwork }: Omit<SeriesCoverProps, 'className'> & {
  title: string; onClose: () => void; wide?: boolean;
}) {
  return <Modal title={title} onClose={onClose} wide={wide} dismissOnBackdrop>
    <SeriesCover {...artwork} highResolution className={enlargedCover} />
  </Modal>;
}

export function FileCover({ fileId, available, seriesCoverKey, ...props }: FileCoverProps) {
  const path = available ? `files/${fileId}` : seriesCoverKey ? `series/${seriesCoverKey}` : undefined;
  const title = available ? 'File cover' : seriesCoverKey ? 'Series cover' : 'No cover';
  return <Cover {...props} path={path} available={Boolean(path)} title={title} />;
}

export function FileCoverDialog({ title, onClose, ...artwork }: Omit<FileCoverProps, 'className'> & {
  title: string; onClose: () => void;
}) {
  return <Modal title={`${title} cover`} onClose={onClose} dismissOnBackdrop>
    <FileCover {...artwork} className={enlargedCover} />
  </Modal>;
}

export function ProviderCoverPreview({ source = 'Metadata provider', ...props }: Parameters<typeof CoverPreview>[0]) {
  return <CoverPreview {...props} source={source} />;
}

export function CoverPreview({ src, largeSrc, title, className, source }: {
  src?: string; largeSrc?: string; title: string; className: string; source?: string;
}) {
  const [open, setOpen] = useState(false);
  const image = <CoverImage src={src} fallbackSrc={largeSrc} className={className} />;
  if (!src && !largeSrc) return image;

  return <>
    <CoverZoomButton label={`Enlarge ${source ? source + ' ' : ''}cover for ${title}`} onClick={() => setOpen(true)}>{image}</CoverZoomButton>
    {open && <Modal title={`${title} · ${source ? source + ' ' : ''}cover`} wide dismissOnBackdrop onClose={() => setOpen(false)}>
      <CoverImage src={largeSrc ?? src} fallbackSrc={src} className={enlargedCover} explicitAction />
    </Modal>}
  </>;
}

function Cover({ rootId, path, available, revision, className, title, highResolution, localOnly, candidatePath, gridThumbnail, priority }: CoverProps & {
  path?: string; available: boolean; title?: string; highResolution?: boolean; localOnly?: boolean; candidatePath?: string; gridThumbnail?: boolean;
}) {
  const src = available ? `${ROOTS_URL}/${rootId}/${path}/cover?revision=${encodeURIComponent(revision)}${localOnly ? '&localOnly=true' : ''}` : undefined;
  if (candidatePath) return <CoverImage src={`${ROOTS_URL}/${rootId}/${candidatePath}?revision=${encodeURIComponent(revision)}`}
    fallbackSrc={src} className={className} title={title} />;
  return <CoverImage src={src && (highResolution ? src + '&highResolution=true' : gridThumbnail ? src + '&thumbnail=true' : src)}
    fallbackSrc={highResolution ? src : undefined} className={className} title={title} gridThumbnail={gridThumbnail} priority={priority} />;
}

function providerPreviewUrl(src?: string, explicitAction = false) {
  return src && /^(?:https?:)?\/\//i.test(src)
    ? metadataProviderRoutes.coverPreview(src, explicitAction)
    : src;
}

export function CoverImage({ src, fallbackSrc, className, title, gridThumbnail = false, explicitAction = false, priority = false }: {
  src?: string; fallbackSrc?: string; className?: string; title?: string; gridThumbnail?: boolean; explicitAction?: boolean; priority?: boolean;
}) {
  const [failed, setFailed] = useState<string[]>([]);
  const image = [src, fallbackSrc].map(url => providerPreviewUrl(url, explicitAction)).find(url => url && !failed.includes(url));
  return (
    <span title={title} className={`${gridThumbnail ? 'relative ' : ''}grid place-items-center overflow-hidden bg-nav-active text-nav-icon ${className ?? ''}`}>
      {image ? <img src={image} alt="" loading={explicitAction || priority ? 'eager' : 'lazy'} decoding="async"
        fetchPriority={priority ? 'high' : undefined} referrerPolicy="no-referrer"
        onError={() => setFailed(urls => [...urls, image])}
        className={gridThumbnail ? 'absolute inset-0 h-full w-full object-cover' :
          'h-full w-full object-cover transition-transform duration-200 group-hover:scale-[1.025] motion-reduce:transform-none'} /> :
        <BookOpen className="size-6" aria-hidden="true" />}
    </span>
  );
}
