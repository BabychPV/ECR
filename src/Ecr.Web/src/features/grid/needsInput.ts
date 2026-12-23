import type { RequiredInputCell } from '@/api/client';
import { t } from '@/shared/i18n';
import { cellKey } from './permissions';

/**
 * ✎ DOCUX L2 (plan `docs/build/UX-REVIEW-document-screen.md` §4): ONE "a value is needed here" model for the grid.
 *
 * Human (26.11): the old "!" in the corner is "barely visible and unclear" - it appeared only after saving and only for methodology
 * inputs, while an empty required template cell was not marked at all. Now the model merges THREE sources known
 * to the client, immediately when the sheet opens:
 *
 * | Source | Level | From |
 * |---|---|---|
 * | template column `isRequired`, cell empty | `block` (the sheet cannot be submitted without it, `ECR-CELL-0422`) | slice |
 * | methodology input (`ECR-CALC-0437`) from the save response | `block` / `warn`, as the server said | PATCH response |
 * | "Missing input" from `calculation-issues` | `warn` | calculation issues list |
 *
 * ⚠ The value is taken FROM THE CURRENT grid data (unsaved edits included): once a value is typed the mark disappears immediately
 * (BUG-10: the counter and the mark no longer diverge).
 * ⚠ Q4 (human's decision): "Required" - in rows that already have at least one value, and in pre-defined template rows; empty
 * "spare" rows added by the person (`Dynamic`/`Mixed`) - without marks. Editable cells only; the totals row - no.
 * ⚠ `isRequiredByMethodology` is a COLUMN attribute ("required for some rows"), not of every cell: by itself it
 * sets no mark (BUG-13); which row needs an input is told by the server (`ECR-CALC-0437`, `MissingInputs`).
 */
export type NeedsLevel = 'block' | 'warn';

export type NeedsSource = 'template' | 'methodology' | 'calcIssue';

export interface NeedsInputCell {
  readonly rowKey: string;
  readonly columnCode: string;
  readonly level: NeedsLevel;
  readonly source: NeedsSource;
  /** Methodology codes that need an input (empty - template or unknown). */
  readonly methodologies: readonly string[];
  /** Row index in the slice (F8 traversal order). */
  readonly rowIndex: number;
  /** Data column index in the slice. */
  readonly columnIndex: number;
  /** ✎ DOCUX L9: the column's owner month (yearly layout); `null`/absent - a column without a month. */
  readonly ownerPeriodKey?: number | null;
}

/** A slice column - only what the model needs. */
export interface NeedsColumn {
  readonly code: string;
  readonly isRequired: boolean;
}

/** A slice row - key and kind (pre-defined or added by a person). */
export interface NeedsRow {
  readonly rowKey: string;
  readonly rowKind?: string | null;
}

/** Grid row model - values by column code, with unsaved edits. */
export type NeedsShownRow = { readonly __rowKey: string } & Readonly<Record<string, unknown>>;

/** A missing input from the calculation issues list (`CalculationIssueDto`, kind `MissingInputs`). */
export interface MissingInputIssue {
  readonly rowKey: string;
  readonly kind: string;
  readonly methodologyCode?: string | null;
  readonly columns?: readonly { readonly code: string }[] | null;
}

export interface NeedsInputSources {
  readonly columns: readonly NeedsColumn[];
  readonly rows: readonly NeedsRow[];
  /** Grid row models in the same order as `rows`; `null` - no data yet. */
  readonly shown: readonly NeedsShownRow[] | null;
  readonly blocked: readonly RequiredInputCell[];
  readonly warnings: readonly RequiredInputCell[];
  readonly issues: readonly MissingInputIssue[];
  /** ✎ Contract doc-ux-server: empty required inputs of the table across ALL rows (`GET …/required-inputs`). */
  readonly server?: readonly { readonly rowKey: string; readonly columnCode: string; readonly level: string; readonly methodologies: readonly string[] }[];
  /** Whether the person can write to the cell (permissions, sheet state, formula). */
  readonly editable: (rowKey: string, columnCode: string) => boolean;
  /**
   * ✎ integ-required-inputs-submit-gap AC-2 (human 02.12: "if my equipment did not work this month - then I
   * submitted and there should be no warnings, but if I go back to draft - yes, they should return"): MONTH columns
   * locked by the workflow (submitted / approved). Their empty inputs are not marked or counted. Not set - nothing.
   */
  readonly lockedColumns?: ReadonlySet<string>;
}

export function isFilledValue(value: unknown): boolean {
  return value !== null && value !== undefined && !(typeof value === 'string' && value.trim() === '');
}

/** A row added by a person (`Dynamic`/`Mixed`) is a "spare" while it has no value at all. */
function isUserRow(row: NeedsRow): boolean {
  return row.rowKind === 'Dynamic' || row.rowKind === 'Mixed';
}

/** Level `block` is stronger than `warn`; a methodology with a name list is fuller than an empty one. */
function merge(known: NeedsInputCell, next: NeedsInputCell): NeedsInputCell {
  const level: NeedsLevel = known.level === 'block' || next.level === 'block' ? 'block' : 'warn';
  const methodologies = [...known.methodologies];
  for (const code of next.methodologies) if (!methodologies.includes(code)) methodologies.push(code);
  const source = known.source === 'template' ? 'template' : next.source === 'template' ? 'template' : known.source;

  return { ...known, level, source, methodologies };
}

/** Cells that need a value, in traversal order (row by row, column by column). */
export function needsInputCells(sources: NeedsInputSources): NeedsInputCell[] {
  const { columns, rows, shown } = sources;
  if (shown === null) return [];

  const rowIndex = new Map(rows.map((row, index) => [row.rowKey, index]));
  const columnIndex = new Map(columns.map((column, index) => [column.code, index]));
  const shownByKey = new Map(shown.map((row) => [row.__rowKey, row]));
  const byCell = new Map<string, NeedsInputCell>();

  const add = (cell: Omit<NeedsInputCell, 'rowIndex' | 'columnIndex'>): void => {
    const y = rowIndex.get(cell.rowKey);
    const x = columnIndex.get(cell.columnCode);
    if (y === undefined || x === undefined) return;
    if (sources.lockedColumns?.has(cell.columnCode) === true) return;
    const row = shownByKey.get(cell.rowKey);
    if (row === undefined || isFilledValue(row[cell.columnCode])) return;
    if (!sources.editable(cell.rowKey, cell.columnCode)) return;

    const full: NeedsInputCell = { ...cell, rowIndex: y, columnIndex: x };
    const key = `${cell.rowKey}\u0000${cell.columnCode}`;
    const known = byCell.get(key);
    byCell.set(key, known === undefined ? full : merge(known, full));
  };

  // 1. Template columns `isRequired` - pre-defined rows and rows that already have a value (Q4).
  const required = columns.filter((column) => column.isRequired);
  if (required.length > 0) {
    rows.forEach((row) => {
      const model = shownByKey.get(row.rowKey);
      if (model === undefined) return;
      if (isUserRow(row) && !columns.some((column) => isFilledValue(model[column.code]))) return;
      for (const column of required) {
        add({ rowKey: row.rowKey, columnCode: column.code, level: 'block', source: 'template', methodologies: [] });
      }
    });
  }

  // 2. Methodology inputs from the save response (`ECR-CALC-0437`).
  for (const cell of sources.blocked) {
    add({ rowKey: cell.rowKey, columnCode: cell.columnCode, level: 'block', source: 'methodology', methodologies: cell.methodologies ?? [] });
  }
  for (const cell of sources.warnings) {
    add({ rowKey: cell.rowKey, columnCode: cell.columnCode, level: 'warn', source: 'methodology', methodologies: cell.methodologies ?? [] });
  }

  // 2b. Server list across all rows (including ones not edited): Block / Warn, as configured in the methodology version.
  for (const cell of sources.server ?? []) {
    // ✎ integ-missing-inputs-optional: `info` - a neutral hint about an empty type in a row without monthly data: not a requirement, not counted.
    if (cell.level === 'info') continue;
    add({ rowKey: cell.rowKey, columnCode: cell.columnCode, level: cell.level === 'block' ? 'block' : 'warn', source: 'methodology', methodologies: cell.methodologies });
  }

  // 3. "Missing input" from the calculation issues list.
  for (const issue of sources.issues) {
    if (issue.kind !== 'MissingInputs') continue;
    const methodologies = issue.methodologyCode == null ? [] : [issue.methodologyCode];
    for (const column of issue.columns ?? []) {
      add({ rowKey: issue.rowKey, columnCode: column.code, level: 'warn', source: 'calcIssue', methodologies });
    }
  }

  return [...byCell.values()].sort((a, b) => a.rowIndex - b.rowIndex || a.columnIndex - b.columnIndex);
}

/**
 * ✎ integ-missing-inputs-optional (P-1203): a NEUTRAL "Required" hint on an empty type/attribute of a row WITHOUT monthly data (server: level `info`).
 * Not a requirement: not part of `needsInputCells` (hence not in "N required cells empty", F8, Issues, ①/⚠) and never blocks.
 */
export interface NeedsInfoCell {
  readonly rowKey: string;
  readonly columnCode: string;
  readonly methodologies: readonly string[];
}

export function needsInputInfoCells(sources: NeedsInputSources): NeedsInfoCell[] {
  // No optional inputs in the answer (most tables): no pass over the rows at all.
  if (sources.shown === null || sources.server?.some((cell) => cell.level === 'info') !== true) return [];
  const shownByKey = new Map(sources.shown.map((row) => [row.__rowKey, row]));
  const counted = new Set(needsInputCells(sources).map((cell) => `${cell.rowKey}\u0000${cell.columnCode}`));
  const rowKeys = new Set(sources.rows.map((row) => row.rowKey));
  const columnCodes = new Set(sources.columns.map((column) => column.code));
  const result: NeedsInfoCell[] = [];
  for (const cell of sources.server ?? []) {
    if (cell.level !== 'info') continue;
    if (!rowKeys.has(cell.rowKey) || !columnCodes.has(cell.columnCode)) continue;
    if (sources.lockedColumns?.has(cell.columnCode) === true) continue;
    const row = shownByKey.get(cell.rowKey);
    if (row === undefined || isFilledValue(row[cell.columnCode])) continue;
    if (!sources.editable(cell.rowKey, cell.columnCode)) continue;
    if (counted.has(`${cell.rowKey}\u0000${cell.columnCode}`)) continue;
    result.push({ rowKey: cell.rowKey, columnCode: cell.columnCode, methodologies: cell.methodologies });
  }

  return result;
}

/** Cell key → explanation of the neutral hint (key as a literal - catalog guard). */
export function needsInputInfoMap(cells: readonly NeedsInfoCell[]): ReadonlyMap<string, string> {
  const map = new Map<string, string>();
  for (const cell of cells) {
    map.set(needsKey(cell.rowKey, cell.columnCode), t('grid.needsInput.hintInfo', { methodologies: cell.methodologies.join(', ') }));
  }

  return map;
}

/** Cell explanation in words (hint, formula bar, live region) - keys as literals (catalog guard). */
export function needsInputHint(cell: NeedsInputCell): string {
  if (cell.source === 'template') return t('grid.needsInput.hintTemplate');
  // ✎ DOCUX (live pass 27.11): a warning (amber) - without "...and the sheet cannot be submitted": it does not block submission. E.g. an empty
  // methodology rule key ("Type of fuel"): the row is not calculated, but can be submitted.
  if (cell.level === 'warn') {
    return cell.methodologies.length === 0
      ? t('grid.legend.requiredWarn')
      : t('grid.needsInput.hintMethodologyWarn', { methodologies: cell.methodologies.join(', ') });
  }
  if (cell.methodologies.length === 0) return t('grid.needsInput.hintMethodologyUnnamed');

  return t('grid.needsInput.hintMethodology', { methodologies: cell.methodologies.join(', ') });
}

/** Model cell key - the same as the grid's `cellKey` (`permissions.ts`). */
export const needsKey = cellKey;

/** Maps for `gridColumns`: cell key → explanation, separately by level. */
export function needsInputMaps(cells: readonly NeedsInputCell[]): {
  readonly blocked: ReadonlyMap<string, string>;
  readonly warning: ReadonlyMap<string, string>;
} {
  const blocked = new Map<string, string>();
  const warning = new Map<string, string>();
  for (const cell of cells) {
    (cell.level === 'block' ? blocked : warning).set(needsKey(cell.rowKey, cell.columnCode), needsInputHint(cell));
  }

  return { blocked, warning };
}

/** How many empty required cells in each column (counter next to the header asterisk). */
export function needsInputByColumn(cells: readonly NeedsInputCell[]): ReadonlyMap<string, number> {
  const counts = new Map<string, number>();
  for (const cell of cells) counts.set(cell.columnCode, (counts.get(cell.columnCode) ?? 0) + 1);

  return counts;
}
