import { Files, FolderCog, Layers, NotebookPen, Puzzle, Settings2 } from 'lucide-react';

export const toolsNavigation = [
  { module: 'duplicates', href: '/tools/duplicates', label: 'Duplicates', icon: Files },
  { module: 'versions', href: '/tools/releases', label: 'Releases and alternatives', icon: Layers },
  { module: 'metadata', href: '/tools/metadata', label: 'Associations and metadata', icon: NotebookPen },
  { module: 'organize', href: '/tools/organize', label: 'Organize', icon: FolderCog },
  { module: 'extensions', href: '/tools/extensions', label: 'Extensions', icon: Puzzle },
  { module: 'maintenance', href: '/tools/maintenance', label: 'Maintenance', icon: Settings2 },
] as const;
