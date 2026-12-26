// Restrict the cheaper refresh to an observed staff-only change in an existing
// published metadata snapshot. Any uncertain or structural mutation retains the
// full refresh. Compare authoritative response fields rather than form strings
// (empty form values and null persisted values can be equivalent).
export function isStaffOnlyMetadataSave(before: object | null, after: object, payload: object): boolean {
  if (!before) return false;
  const values = payload as Record<string, unknown>;
  if (!Array.isArray(values.staff) || values.clearMetadata === true ||
      values.cover != null || values.coverReview != null || values.providerReview != null ||
      values.providerLinks !== undefined ||
      (values.fieldReviews && Object.keys(values.fieldReviews).length !== 0)) return false;
  const old = before as Record<string, unknown>;
  const saved = after as Record<string, unknown>;
  const keys = new Set([...Object.keys(old), ...Object.keys(saved)]);
  const emptyVariants = (value: unknown) => value == null || (Array.isArray(value) && value.length === 0);
  const changed = [...keys].filter(key => {
    // The editor serializes a previously absent optional title-variant list
    // as []; both represent no language annotations and do not change titles.
    if (key === 'titleVariants' && emptyVariants(old[key]) && emptyVariants(saved[key])) return false;
    return JSON.stringify(old[key]) !== JSON.stringify(saved[key]);
  });
  return changed.length === 1 && changed[0] === 'staff';
}
