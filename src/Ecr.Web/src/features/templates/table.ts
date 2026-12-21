import type { TableDto } from '@/api/types';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';

/**
 * The table draft in the editor (`W5.1`).
 *
 * ⚠ A type separate from `TableDto` — the same argument as `SheetDraft` against
 * `SheetDto`: the DTO has `id`, `columns` and `rows`, all three counted by the server, and the form
 * does not manage them.
 */
export interface TableDraft {
  /** The table code; does not change after creation — it is its address in the API. */
  readonly code: string;
  readonly nameL10n: LocalizedValue;
  readonly ordinal: number | null;
  readonly layoutKind: TableDto['layoutKind'];
  readonly rowMode: TableDto['rowMode'];
  readonly maxDynamicRows: number | null;

  /** Whether this is a new draft: the code of a new one can still be typed. */
  readonly isNew: boolean;
}

/**
 * The layouts — exactly those in the domain list.
 *
 * ⛔ The list is written out, not assembled from a string: the label
 * `t(\`tableDef.layout${kind}\`)` is invisible to the guard "every string the client
 * asks for is in the catalog" (`D2-172`).
 */
export const TableLayoutKinds: readonly TableDto['layoutKind'][] = [
  'MonthsInColumns',
  'MonthsInRows',
  'Static',
  'PerPeriodInstance',
];

/** The ways of forming rows — the same reason for a written-out list. */
export const TableRowModes: readonly TableDto['rowMode'][] = ['Fixed', 'Dynamic', 'Mixed'];

/** An empty draft of a new table. */
export function emptyDraft(nextOrdinal: number): TableDraft {
  return {
    code: '',
    nameL10n: {},
    ordinal: nextOrdinal,
    layoutKind: 'PerPeriodInstance',
    rowMode: 'Fixed',
    maxDynamicRows: null,
    isNew: true,
  };
}

/** A draft from an existing table — for editing. */
export function draftOf(table: TableDto): TableDraft {
  return {
    code: table.code,
    nameL10n: { ...(table.nameL10n.values ?? {}) },
    ordinal: table.ordinal,
    layoutKind: table.layoutKind,
    rowMode: table.rowMode,
    maxDynamicRows: table.maxDynamicRows,
    isNew: false,
  };
}

/**
 * What exactly prevents saving the draft.
 *
 * ⛔ Audit pass 8, lane7, item 10: `CodeEmpty` and `CodeInvalid` were ONE
 * value (`'Code'`) — the message "give the code a code" did not change when the
 * cause was actually invalid characters (`[`, `]`, `-`), not an
 * empty field. The field is already filled, the message says "fill in" — and
 * the person looks for what is wrong instead of seeing the reason.
 */
export type TableBlocker = 'CodeEmpty' | 'CodeInvalid' | 'Name';

/**
 * Why the draft cannot be saved yet; `null` — it can.
 *
 * ⛔ Not a copy of the server rules (for example, the row ceilings for a non-dynamic
 * table) — the same question, asked earlier, by the same set of checks
 * as `SheetDraft.whyCannotSave`: the server rejects an invalid code by itself too.
 */
export function whyCannotSave(draft: TableDraft): TableBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';

  if (Object.values(draft.nameL10n).every((text) => text.trim().length === 0)) return 'Name';

  return null;
}
