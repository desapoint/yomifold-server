// Presentation of already projected publication labels, not a filename parser
// or a source of canonical IDs. Keep the exact numeric and suffix ordering
// aligned with PublicationChapterOrdering.SortKey on the server.
export function canonicalNumericLabel(label: string | null): string | null {
  if (!label || label.length > 4096 || !/^0*\d{1,6}(\.\d{1,6})?$/.test(label.trim())) return null;
  const [whole = '', fraction = ''] = label.trim().split('.');
  const normalized = whole.replace(/^0+/, '') || '0';
  const decimals = fraction.replace(/0+$/, '');
  return decimals ? normalized + '.' + decimals : normalized;
}

export function publicationLabelSortKey(label: string): string {
  const text = label.trim().replace(/\s+/g, ' ');
  const base = /^[\d.]+/.exec(text)?.[0];
  const number = base ? canonicalNumericLabel(base) : null;
  if (number === null || base === undefined) return '2' + text.toUpperCase();
  const [whole = '', fraction = ''] = number.split('.');
  let suffix = text.slice(base.length).trim().toUpperCase();
  const ordinal = /^(PART |#)(\d{1,4})$/.exec(suffix);
  if (ordinal) suffix = ordinal[1] + (ordinal[2] ?? '').padStart(4, '0');
  return '1' + whole.padStart(7, '0') + '.' + fraction.padEnd(6, '0') + '.' + suffix;
}

export function comparePublicationLabels(left: string, right: string): number {
  const a = publicationLabelSortKey(left), b = publicationLabelSortKey(right);
  return a < b ? -1 : a > b ? 1 : 0;
}
