import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cellKey, decide } from './permissions';
import { manualCellOf, overridesFormula } from './formulaOverride';
import { rowIndexOf } from './rowIndex';

/**
 * Cell state (`ФВ-14.18`, `D-128`).
 *
 * ⛔ The order of values in the type is the PRIORITY order, and it is not arbitrary.
 * A cell can be in several states at once (an unsaved edit in a rounded
 * value; computed and at the same time read-only), but only one can be shown.
 * The chosen order follows one rule: **show what the user
 * can change right now**.
 */
export type CellStateName = 'orphaned' | 'dirty' | 'rounded' | 'calculated' | 'readOnly';

/** States in descending priority order. */
const Priority: readonly CellStateName[] = [
  // Orphaned row first: it blocks submitting the whole document (`ФВ-8.13`),
  // and learning about it from the `ECR-SUB-4221` refusal is learning too late.
  'orphaned',

  // Unsaved edit: the only state that disappears by itself as soon as "Save"
  // is pressed. Hiding it behind "computed" would mean losing the edit silently.
  'dirty',

  // Rounding on paste (`D-116`): shown only on changed cells,
  // otherwise the "N values rounded" counter loses its meaning.
  'rounded',

  // Computed: not forbidden, but will change on the next recalculation.
  'calculated',

  // Read-only — the widest and quietest state, hence the last one.
  'readOnly',
];

/** What the client knows about a cell beyond what arrived in the slice. */
export interface LocalCellFlags {
  /** Keys of cells with unsaved edits. */
  readonly dirty: ReadonlySet<string>;

  /** Keys of cells whose value was rounded on paste. */
  readonly rounded: ReadonlySet<string>;
}

/** Empty set of local marks — for read-only views. */
export const NoLocalFlags: LocalCellFlags = { dirty: new Set(), rounded: new Set() };

/**
 * Determines the cell state.
 *
 * ⚠ A pure function over the slice and two sets — which is why it can be tested
 * without mounting the grid. A state computed inside a RevoGrid callback
 * could be checked only via the web component's DOM, i.e. in practice never.
 */
export function cellStateOf(
  slice: TableSliceDto,
  rowKey: string,
  column: ColumnDto,
  flags: LocalCellFlags = NoLocalFlags,

  // ⛔ Stage 3 audit, lane "Documents core": after Submit the whole table becomes
  // `readOnly` (`DocumentPage.tsx`: `readOnly = !isEditable(state)`,
  // passed down to `DocumentGrid` → RevoGrid `readonly`), but `decide()` knows nothing about it
  // — the server decides a cell's editability from the column/row/
  // period/grants, not from the SUBMISSION state (`AccessDecisionService.Decide`).
  // Without this flag a cell that none of those rules forbids remained, after
  // Submit, either WITHOUT any state (`active.readOnly === false`)
  // — i.e. looking like an ordinary editable one, and a click on it silently did nothing:
  // no hatched background, no `cursor: not-allowed`, no hint,
  // NO signal in the cell itself (the only hints — the sheet status badge and
  // the vanished import toolbar, both OUTSIDE the grid).
  //
  // ✎ P-1201-SUBMIT-LOCK: a submitted sheet is locked for everyone; exception — the anchor text (AN-142, `gridReadOnlyFor`).
  gridReadOnly = false,

  // ⛔ `CL-03`: here stood `slice.rows.find(...)` — a linear search for EVERY
  // visible cell on EVERY redraw. On 500×60 that is 500 comparisons per
  // cell, paid by the hottest grid callback (`cellProperties`).
  //
  // ⚠ The map is memoized by the `slice.rows` array (`rowIndex.ts`), so a call
  // without this parameter builds nothing anew. The parameter is kept explicit for
  // a caller that already holds the map from above (`DocumentGrid` after `CL-04`).
  rows: ReadonlyMap<string, RowDto> = rowIndexOf(slice),
): CellStateName | null {
  const key = cellKey(rowKey, column.code);
  const decision = decide(slice, rowKey, column);
  const row = rows.get(rowKey);

  const active: Record<CellStateName, boolean> = {
    orphaned: row?.isOrphaned === true,
    dirty: flags.dirty.has(key),
    rounded: flags.rounded.has(key),

    // ⚠ A computed cell is recognized by the refusal REASON, not by a separate
    // flag: the server computes the reason, and a second flag would have to be kept
    // in sync with it — i.e. sooner or later it would diverge.
    calculated:
      decision.reason === 'CalculatedCell' ||
      // ✎ D-461: a formula cell that CAN be replaced by a manual value is still computed by the formula — the `ƒ` sign stays
      // until it has a manual value (then — its own mark `ecr-cell-formula-manual`).
      (decision.editable &&
        overridesFormula(slice, rowKey, column.code) &&
        manualCellOf(slice, rowKey, column.code) === null),
    readOnly: gridReadOnly || !decision.editable,
  };

  return Priority.find((state) => active[state]) ?? null;
}

/**
 * CSS classes for the state.
 *
 * ⚠ A string is returned, not an object: RevoGrid's `cellProperties` accepts exactly
 * `class` as a string, and building it at the call site would sprawl across columns.
 */
export function cellStateClass(state: CellStateName | null): string {
  if (state === null) return '';

  return `ecr-cell ecr-cell--${kebab(state)}`;
}

/**
 * ✎ D-442: sheet grid class in which "read-only" is shown WITHOUT hatching — an approved sheet
 * (mockup `docs/design/hybrid/screen-document.js`: «Figures keep full contrast; nothing is hatched»).
 *
 * ⛔ ONLY the hatching is removed (`cell-states.css`, `.ecr-sheet-locked`): the lock in the cell corner and
 * `cursor: not-allowed` stay — this is the second state carrier per `D-128`, without which "read-only"
 * would rest on the gray background alone.
 *
 * ⚠ A submitted sheet is not included here: its hatching stays.
 */
export function sheetLockClass(sheetState: string | undefined): string | undefined {
  return sheetState === 'Approved' ? 'ecr-sheet-locked' : undefined;
}

/**
 * Whether the sheet's row COMPOSITION (add / delete row) is closed by the sheet state: creating and deleting rows
 * is rejected by the server on `Submitted`/`Approved`.
 */
export function rowsLockedBySheet(sheetState: string | undefined): boolean {
  return sheetState === 'Submitted' || sheetState === 'Approved';
}

/**
 * AN-142 (Q-17): the grid of a SUBMITTED sheet is not locked entirely when the server itself returned in the slice at least one
 * editable cell - the year anchor text (`Collection:MonthColumnRouting`) is edited even on a submitted sheet, while the rest
 * (numbers, key, Lookup) the server refuses with `DocumentSubmitted` per cell.
 *
 * ⚠ The client guesses nothing: the decision is only `slice.cellPermissions` (`decide`). A submitted sheet with no
 * editable cell (the usual case) stays fully "read-only", as before. `Approved` and a draft
 * are not included here: the first is locked, the second is not `readOnly` anyway.
 */
export function gridReadOnlyFor(pageReadOnly: boolean, sheetState: string | undefined, slice: TableSliceDto | undefined): boolean {
  if (!pageReadOnly || sheetState !== 'Submitted' || slice === undefined) return pageReadOnly;

  for (const column of slice.columns) {
    for (const row of slice.rows) {
      if (decide(slice, row.rowKey, column).editable) return false;
    }
  }

  return true;
}

/** `readOnly` → `read-only`; other names are already in the right form. */
function kebab(state: CellStateName): string {
  return state.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);
}
