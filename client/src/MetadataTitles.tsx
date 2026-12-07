import { ArrowUpDown, Check, Pencil, Plus, Trash2, X } from 'lucide-react';
import { useState } from 'react';
import type { ReactNode } from 'react';
import { Select } from './Select';
import { Button } from './ui';

export type TitleVariant = { title: string; language: string | null; romanized?: boolean; original?: boolean };
export type TitleOption = { value: string; label: string };
const languages = new Intl.DisplayNames(['en'], { type: 'language' });

export function titleKey(title: string) {
  return title.normalize('NFKC').trim().replace(/\s+/g, ' ').toLowerCase();
}

export function titleVariant(title: string, variants: TitleVariant[]): TitleVariant | undefined {
  return variants.find(variant => titleKey(variant.title) === titleKey(title));
}

export function variantChoice(variant?: TitleVariant) {
  if (variant?.romanized) return variant.language ? variant.language + '-ro' : 'romanized';
  return variant?.language ?? (variant?.original ? 'original' : 'unknown');
}

export function setTitleVariant(variants: TitleVariant[], title: string, choice: string) {
  const remaining = variants.filter(item => titleKey(item.title) !== titleKey(title));
  if (choice === 'unknown' || !title.trim()) return remaining;
  const previous = titleVariant(title, variants);
  const romanized = choice === 'romanized' || choice.endsWith('-ro');
  const language = choice === 'original' || choice === 'romanized' ? previous?.language ?? null
    : romanized ? choice.slice(0, -3) : choice;
  return [...remaining, {
    title: title.trim(), language, romanized,
    original: choice === 'original' || !romanized && language === previous?.language && previous?.original === true,
  }];
}

export function TitleLanguageSelect({ label, value, options, disabled, onChange }: {
  label: string; value: string; options: TitleOption[]; disabled?: boolean; onChange: (value: string) => void;
}) {
  const romanizations = options.filter(option => ['zh', 'ja', 'ko'].includes(option.value)).map(option =>
    ({ value: option.value + '-ro', label: option.label + ' · Romanized' }));
  const selectable = [{ value: 'unknown', label: 'Unspecified' }, ...options, ...romanizations];
  if (!selectable.some(option => option.value === value))
    selectable.push({ value, label: value.endsWith('-ro') ? languageName(value.slice(0, -3)) + ' · Romanized' : languageName(value) });
  return <Select label={label} hideLabel value={value} options={selectable} className="w-36 shrink-0" disabled={disabled} onChange={onChange} />;
}

function languageName(language: string) {
  return languages.of(language) ?? language.toUpperCase();
}

export function TitleLanguageBadge({ variant }: { variant?: TitleVariant }) {
  const language = variant?.language ? languageName(variant.language) : undefined;
  const label = variant?.romanized ? (language ? language + ' · Romanized' : 'Romanized')
    : language ?? (variant?.original ? 'Original' : undefined);
  const code = variant?.language?.toUpperCase();
  const badge = variant?.romanized ? (code ? code + ' · ROM' : 'ROM') : code ?? (variant?.original ? 'ORIG' : undefined);
  return label ? <span title={label} aria-label={label}
    className="shrink-0 rounded border border-line bg-inset px-1 text-[10px] font-semibold leading-4 text-muted">{badge}</span> : null;
}

const pillAction = 'grid size-6 place-items-center rounded-full border-0 bg-transparent p-0 text-muted enabled:cursor-pointer enabled:hover:bg-nav-hover enabled:hover:text-ink focus-visible:outline-offset-0 disabled:opacity-65';

export function AlternateTitleEditor({ values, variants, defaultLanguage, options, onSave, onRemove, onPromote, disabled, fieldAction }: {
  values: string[]; variants: TitleVariant[]; defaultLanguage: string; options: TitleOption[];
  onSave: (previous: string | undefined, title: string, language: string) => void;
  onRemove: (title: string) => void; onPromote: (title: string) => void; disabled?: boolean; fieldAction?: ReactNode;
}) {
  const [entry, setEntry] = useState('');
  const [language, setLanguage] = useState<string>();
  const [editing, setEditing] = useState<string>();
  const [error, setError] = useState('');

  function reset() {
    setEntry('');
    setLanguage(undefined);
    setEditing(undefined);
    setError('');
  }

  const selectedLanguage = language ?? defaultLanguage;
  function submit() {
    if (!entry.trim()) return;
    if (values.some(title => title !== editing && titleKey(title) === titleKey(entry))) {
      setError('This alternate title is already listed.');
      return;
    }
    onSave(editing, entry.trim(), selectedLanguage);
    reset();
  }

  return <section aria-label="Alternate titles" className={`grid min-w-0 items-start gap-2
    ${fieldAction ? 'grid-cols-[minmax(0,1fr)_auto]' : ''}`}>
    <h3 className="col-span-full m-0 text-base font-medium">Alternate titles</h3>
    {!!values.length && <ul className="m-0 flex min-w-0 list-none flex-wrap items-center gap-1.5 rounded-lg border border-control bg-field p-1.5">
      {values.map(title => <li key={title} className={`inline-flex min-w-0 max-w-full flex-wrap items-center gap-1 rounded-full border
        bg-nav-active py-0.5 ps-2.5 pe-0.5 text-sm leading-tight text-ink ${editing === title ? 'border-accent' : 'border-nav-line'}`}>
        <span className="min-w-0 wrap-anywhere">{title}</span>
        <TitleLanguageBadge variant={titleVariant(title, variants)} />
        <div className="flex shrink-0 items-center">
          <button type="button" className={pillAction} title="Use as main title" aria-label={'Use ' + title + ' as main title'}
            disabled={disabled} onClick={() => { onPromote(title); reset(); }}>
            <ArrowUpDown className="size-3.5" aria-hidden="true" />
          </button>
          <button type="button" className={pillAction} aria-label={'Edit alternate title ' + title} title="Edit alternate title"
            disabled={disabled} onClick={() => { setEditing(title); setEntry(title); setLanguage(variantChoice(titleVariant(title, variants))); setError(''); }}>
            <Pencil className="size-3.5" aria-hidden="true" />
          </button>
          <button type="button" className={pillAction} aria-label={'Remove alternate title ' + title} title="Remove alternate title"
            disabled={disabled} onClick={() => { onRemove(title); if (editing === title) reset(); }}>
            <Trash2 className="size-3.5" aria-hidden="true" />
          </button>
        </div>
      </li>)}
    </ul>}
    {fieldAction && <div className="col-start-2 row-start-2">{fieldAction}</div>}
    <div className={`flex min-w-0 flex-wrap items-center gap-2 ${values.length ? 'col-span-full' : 'col-start-1 row-start-2'}`}>
      <input className="min-w-0 flex-1" aria-label={editing ? 'Edit alternate title' : 'New alternate title'}
        placeholder={editing ? 'Edit alternate title' : 'Add alternate title'} maxLength={300} value={entry}
        disabled={disabled || (!editing && values.length >= 32)} onChange={event => { setEntry(event.target.value); setError(''); }}
        onKeyDown={event => { if (event.key === 'Enter' && !event.nativeEvent.isComposing) { event.preventDefault(); submit(); } }} />
      <TitleLanguageSelect label="Alternate title language" value={selectedLanguage} options={options} disabled={disabled} onChange={setLanguage} />
      <Button type="button" variant="secondary" icon={editing ? Check : Plus}
        disabled={disabled || !entry.trim() || (!editing && values.length >= 32)} onClick={submit}>
        {editing ? 'Save title' : 'Add title'}
      </Button>
      {editing && <Button type="button" variant="ghost" icon={X} aria-label="Cancel title edit" onClick={reset} />}
    </div>
    {error && <p className="col-span-full m-0 text-sm text-danger" role="alert">{error}</p>}
  </section>;
}

export function AlternateTitleBadges({ titles, variants }: { titles: string[]; variants: TitleVariant[] }) {
  return <ul className="m-0 flex list-none flex-wrap gap-1.5 p-0">
    {titles.map(title => <li key={title} className="inline-flex min-w-0 flex-wrap items-center gap-1.5 rounded-full border border-line px-2 py-1 text-xs">
      <span className="min-w-0 wrap-anywhere">{title}</span><TitleLanguageBadge variant={titleVariant(title, variants)} />
    </li>)}
  </ul>;
}
