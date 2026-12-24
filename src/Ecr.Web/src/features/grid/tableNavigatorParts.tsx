import type { JSX } from 'react';
import type { DocumentTableDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import type { TableTreeItem } from './tableTreeModel';

export interface TableNavigatorProps {
  /** `id` of the panel — the toggle refers to it (`aria-controls`). */
  readonly id: string;
  /** All sheet tables with states, in template order. */
  readonly items: readonly TableTreeItem[];
  readonly selectedTableInstanceId: number | undefined;
  /** The person picked a table (click, Enter, space). */
  readonly onSelect: (tableInstanceId: number) => void;
  readonly hidden?: boolean;
  /** The "‹ Hide" button in the panel header (✎ ui-sheet-focus): without it the toggle was only an icon in the table row. */
  readonly onCollapse?: () => void;
  /** AN-69: how many rows of the table (by code) the calculation did not cover with any rule; no entry - no mark. */
  readonly issueCounts?: ReadonlyMap<string, number>;
}

/** Table name in the interface language; without a translation — the code. */
export function tableName(table: DocumentTableDto): string {
  return localized(table.tableNameL10n) || table.tableCode;
}

/** Outline icon — the mockup set (`kit.js`, `I`), no icon library in the chunk. */
export function Icon({ path, size = 16 }: { readonly path: string; readonly size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={path} />
    </svg>
  );
}
