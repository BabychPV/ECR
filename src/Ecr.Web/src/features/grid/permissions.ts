import type { ColumnDto, TableSliceDto } from '@/api/types';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { overridesFormula } from './formulaOverride';

/**
 * Cell permissions come **from the server** and are displayed, not guessed.
 *
 * ⚠ The client does not repeat the access rules. An attempt to compute them here would yield a second
 * implementation of RBAC, period state and document status, and sooner or later it would
 * show a cell as editable where the server will refuse, or greyed out where it
 * will allow. Both cases look like a system error, not like permissions.
 */

/**
 * Why the cell cannot be edited.
 *
 * ⛔ The list **repeats verbatim** `Ecr.Domain.Enums.EditDenyReason`, and this is
 * verified by the architecture test
 * `Кожна_причина_заборони_має_підказку_на_клієнті`. Before the audit (`A7-02`) there
 * were five own names here, three of which did not match the server ones
 * (`ReadOnlyColumn` vs `ColumnReadOnly`, `Calculated` vs
 * `CalculatedCell`, an invented `Orphaned`). Consequence: **no** reason
 * was recognized, all fell into the fallback, and for every grey
 * cell the user saw "no permission", even when the reason was a closed period
 * or a submitted document.
 */
export type DenyReason =
  | 'NoGrant'
  | 'PeriodNotOpenYet'
  | 'PeriodClosed'
  | 'OutOfAccessWindow'
  | 'DocumentSubmitted'
  | 'DocumentApproved'
  | 'ColumnReadOnly'
  | 'RowReadOnly'
  | 'CalculatedCell'
  | 'ProjectArchived'
  | 'ArchivingInProgress'
  | 'BusinessRule'
  | 'SimulationReadOnly'
  | 'OutsidePermitWindow'
  | 'InsufficientGrantLevel'
  | 'LockedByOwner'
  | 'AssignmentFilled'
  | 'AssignmentValidated'
  | 'AssignmentExpired'
  | 'NotAssignedToYou'
  | 'RowLocked'
  | 'DependentMonthsLocked'
  | 'StandInMayNotReopenApproved';

/** Decision about the cell. */
export interface CellDecision {
  editable: boolean;
  reason: DenyReason | null;
  /** Tooltip text; empty if editing is allowed. */
  hint: string;
}

const Editable: CellDecision = { editable: true, reason: null, hint: '' };

/**
 * Keys of the reason texts.
 *
 * ⚠ The tooltip names the REASON, not "unavailable". A user who sees a grey
 * cell without explanation goes to the administrator, who goes to the developer; this is
 * more expensive than any line of text.
 *
 * ⛔ These are KEYS, not texts. Before `A7-12` the table contained ready-made Ukrainian
 * strings, i.e. a dictionary in the bundle, which D-95 directly forbids: adding a language
 * would mean rebuilding the client. The values come from the catalog together with
 * the rest of the interface.
 */
const Hints: Record<DenyReason, string> = {
  NoGrant: 'deny.NoGrant',
  PeriodNotOpenYet: 'deny.PeriodNotOpenYet',
  PeriodClosed: 'deny.PeriodClosed',
  OutOfAccessWindow: 'deny.OutOfAccessWindow',
  DocumentSubmitted: 'deny.DocumentSubmitted',
  DocumentApproved: 'deny.DocumentApproved',
  ColumnReadOnly: 'deny.ColumnReadOnly',
  RowReadOnly: 'deny.RowReadOnly',
  CalculatedCell: 'deny.CalculatedCell',
  ProjectArchived: 'deny.ProjectArchived',
  ArchivingInProgress: 'deny.ArchivingInProgress',
  BusinessRule: 'deny.BusinessRule',
  SimulationReadOnly: 'deny.SimulationReadOnly',
  OutsidePermitWindow: 'deny.OutsidePermitWindow',
  InsufficientGrantLevel: 'deny.InsufficientGrantLevel',
  LockedByOwner: 'deny.LockedByOwner',
  AssignmentFilled: 'deny.AssignmentFilled',
  AssignmentValidated: 'deny.AssignmentValidated',
  AssignmentExpired: 'deny.AssignmentExpired',
  NotAssignedToYou: 'deny.NotAssignedToYou',
  // ✎ B75: the row is locked for a date range by another person.
  RowLocked: 'deny.RowLocked',
  // ✎ B79: calculations of approved months depend on the shared column.
  DependentMonthsLocked: 'deny.DependentMonthsLocked',
  StandInMayNotReopenApproved: 'deny.StandInMayNotReopenApproved',
};

/** Cell key in the permissions dictionary that the server returns. */
export function cellKey(rowKey: string, columnCode: string): string {
  return `${rowKey}:${columnCode}`;
}

/**
 * Row from the cell key: the inverse of `cellKey`.
 *
 * ⛔ Lives NEXT TO `cellKey`, not at the place of use: two definitions of
 * how the key is joined would diverge on the very first change of the separator, and would diverge
 * silently, since the inverse transform on a wrong key does not fail, it
 * simply returns the wrong row.
 *
 * ⚠ Splits on the FIRST separator: `rowKey` is a GUID in `N` format (the server
 * issues it itself, `FR-3.2`), it has no colons, whereas a column code
 * can theoretically contain anything, and the tail must remain the tail.
 */
export function rowKeyOfCellKey(key: string): string {
  const separator = key.indexOf(':');

  return separator < 0 ? key : key.slice(0, separator);
}

/**
 * Decision about the cell.
 *
 * ⛔ Q-191 (phase 2 audit). The order of checks matters, and before this fix
 * it was INVERTED relative to the server: the client asked "calculated column?"/
 * "read-only column?" LOCALLY and FIRST, while the server `slice.cellPermissions`
 * (where `EditRules.CanEdit` already resolved the reason through the full queue: simulation ->
 * project archive -> archiving -> period -> access window -> sheet state -> only
 * THEN calculated column -> read-only column -> read-only row) was looked at
 * LAST. Consequence: a submitted document or an archived project on a calculated
 * cell showed "the cell is calculated by the system", true locally, but
 * not the reason that actually stands higher in the server queue. Not an access hole
 * (`PatchCellsHandler` checks `CanEdit` on the server regardless of
 * the tooltip), but the user was shown the wrong riddle.
 *
 * The correct order: the SERVER dictionary is the source of truth and is checked
 * FIRST, because it already accounts for the full `CanEdit` queue. The local heuristic
 * (`CalculatedCell`/`ColumnReadOnly`) remains only as a FALLBACK for a
 * cell that is not in the dictionary (the server returns only deviations, see below)
 * otherwise the owner of all rights on a freshly loaded slice would see "no
 * permission" on a cell that nobody can edit.
 */
export function decide(slice: TableSliceDto, rowKey: string, column: ColumnDto): CellDecision {
  // ⛔ Paging (owner decision 21.12): a row that is not loaded yet is a grey placeholder with no key - it is NOT editable until
  // its page lands (no version, permissions or defaults to write it with). Every write path (editor, fill, paste) asks here.
  if (rowKey === '') return { editable: false, reason: null, hint: t('grid.rowLoading') };

  const permission = slice.cellPermissions[cellKey(rowKey, column.code)];

  // ⚠ A missing entry means ALLOW. The server returns only deviations: a 500×60
  // dictionary with permissions for every cell would weigh more than the data itself.
  // `'None'` is treated the same way: it is an explicit permission from the server, not "no
  // data", and both mean "look at the local heuristic below".
  if (permission !== undefined && permission !== 'None') {
    const reason = reasonOf(permission);
    if (reason === 'DependentMonthsLocked') {
      const decision = deny(reason);
      const detail = dependentMonthsDetail(dependentMonthsOf(slice, column.code));

      return detail === '' ? decision : { ...decision, hint: `${decision.hint} ${detail}` };
    }

    return reason === null
      ? { editable: false, reason: null, hint: t('deny.Unknown', { reason: permission }) }
      : deny(reason);
  }

  if (column.dataType === 'Formula' || column.dataType === 'Calculated') {
    // ✎ D-461: the server removed `CalculatedCell` (the `Document.OverrideFormula` right + the formula allows, or the cell is already
    // manual), so there is no entry in the dictionary, and the local heuristic must not return the denial.
    return overridesFormula(slice, rowKey, column.code) ? Editable : deny('CalculatedCell');
  }

  if (column.isReadOnly) return deny('ColumnReadOnly');

  return Editable;
}

/**
 * The reason returned by the server.
 *
 * ⛔ An unknown name does NOT mean "allowed" and does not mean "no permission": it is a new
 * reason the client does not know yet. Showing "no permission" instead
 * would be lying to the user; therefore the fallback has its own text, and the
 * architecture test prevents the list from diverging from the server.
 */
function reasonOf(permission: string): DenyReason | null {
  return permission in Hints ? (permission as DenyReason) : null;
}

/**
 * Text of the deny reason by its server name, or `null` for an unknown one.
 *
 * ⚠ The same text as in the grey cell tooltip: the import preview refusal
 * (`deny.<EditDenyReason>`, `V-10`) and the grey grid cell are one and the same
 * reason, and there must not be two wordings for it.
 */
export function denyText(reason: string): string | null {
  const known = reasonOf(reason);

  return known === null ? null : deny(known).hint;
}

/**
 * The reason a person cannot add a row (D9, Land acceptance): in EVERY
 * input cell of the slice (all columns x all rows) the server rejected the edit precisely by grant. Then the "Add row" button
 * would only promise what the server will reject; it is disabled with the same tooltip
 * as the grey cell.
 *
 * ⚠ The client does not guess permissions: the conclusion is drawn only from the server's own `cellPermissions`. An empty
 * table (no rows the server could answer for) gives `null`: the button stays,
 * and the server's refusal will be shown by `useAddRow` with a localized text.
 */
export function addRowDenialOf(slice: TableSliceDto): { reason: DenyReason; hint: string } | null {
  if (slice.rows.length === 0) return null;

  // ⚠ The server decides at the ROW level (`CanCreateRowsAsync`), while grants are per column: it is enough to have
  // one field of any input column allowed by grant for the button to stay active.
  const columns = slice.columns.filter(
    (candidate) => candidate.dataType !== 'Formula' && candidate.dataType !== 'Calculated' && !candidate.isReadOnly,
  );
  if (columns.length === 0) return null;

  let found: DenyReason | null = null;

  for (const column of columns) {
    for (const row of slice.rows) {
      const permission = slice.cellPermissions[cellKey(row.rowKey, column.code)];
      if (permission !== 'NoGrant' && permission !== 'InsufficientGrantLevel') return null;
      found ??= permission;
    }
  }

  return found === null ? null : { reason: found, hint: deny(found).hint };
}

/** ✎ B79 (quiz 16.11): a sheet whose approved months depend on a column (`dependentMonths` of the slice, `sheets` of the 403 refusal). */
export interface DependentMonthsBlock {
  readonly sheetCode: string;
  /** Period keys `Year*100+No`. */
  readonly months: readonly number[];
}

/** Sheets and months that lock the slice column (`dependentMonths`); empty means none. */
export function dependentMonthsOf(slice: TableSliceDto, columnCode: string): readonly DependentMonthsBlock[] {
  return slice.dependentMonths?.[columnCode] ?? [];
}

/**
 * ✎ B79 (quiz 16.11, human: "and the user must see why"): "SHEET_B: March; SHEET_C: January, April", sheets
 * whose APPROVED months depend on the column; month names come from the catalog (`periods.month.N`), no new key.
 * Empty means there are no sheets (the tooltip stays ordinary).
 */
export function dependentMonthsDetail(blocks: readonly DependentMonthsBlock[]): string {
  return blocks
    .filter((block) => block.months.length > 0)
    .map((block) => `${block.sheetCode}: ${block.months.map((key) => formatMonthName(key % 100)).join(', ')}`)
    .join('; ');
}

function deny(reason: DenyReason): CellDecision {
  // ⚠ The text is taken at decision time, not at module load: the catalog
  // arrives from the server later than the imports, and a table computed in advance would
  // permanently freeze the keys themselves.
  return { editable: false, reason, hint: t(Hints[reason]) };
}

/**
 * Whether the cell needs explicit confirmation before editing (`FR-2.16`, `#43`).
 *
 * ⛔ `AllowWithConfirmation` is the THIRD behavior of `FR-2.16`, separate from
 * `ReadOnly`/`Hide` (the cell is denied, and here it will not be) and from `Warn`
 * (a mark after the fact, here a separate question). Before this function the client had no way
 * to learn that this particular allowed cell requires
 * confirmation: the server returned only deviations (`cellPermissions`), and
 * an allowed cell with no entry in this dictionary looked the same as any
 * other allowed one.
 *
 * ⚠ Returns an EXPLANATION, not a `boolean`: a confirmation dialog without a reason is
 * the same riddle the comment above `DenyReason` warns against.
 */
export function confirmationOf(
  slice: TableSliceDto,
  rowKey: string,
  column: ColumnDto,
): string | null {
  return slice.cellConfirmations[cellKey(rowKey, column.code)] ?? null;
}

/**
 * Cells of the package (paste, drag) that require confirmation
 * (`FR-2.16`): one dialog per package names exactly their count.
 */
export function cellsNeedingConfirmation<T extends { rowKey: string; columnCode: string }>(
  slice: TableSliceDto,
  cells: readonly T[],
): T[] {
  return cells.filter((cell) => slice.cellConfirmations[cellKey(cell.rowKey, cell.columnCode)] !== undefined);
}

/**
 * Guard for paste: returns the denial reason or <c>null</c>.
 *
 * This is the same predicate used by the paste planner, so that
 * "the cell is grey" and "paste will not go here" never diverge.
 */
export function guardOf(slice: TableSliceDto): (rowKey: string, columnCode: string) => string | null {
  const columns = new Map(slice.columns.map((column) => [column.code, column]));

  return (rowKey, columnCode) => {
    const column = columns.get(columnCode);
    if (column === undefined) return t('grid.unknownColumn', { column: columnCode });

    const decision = decide(slice, rowKey, column);

    return decision.editable ? null : decision.hint;
  };
}
