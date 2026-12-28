import type { ReactNode } from 'react';

export function ChapterListFrame({ children }: { children: ReactNode }) {
  return <ul aria-label="Series chapters" role="list" className="m-0 list-none divide-y divide-line p-0">{children}</ul>;
}
