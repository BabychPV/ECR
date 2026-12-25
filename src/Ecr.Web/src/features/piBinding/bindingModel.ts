import type { TemplateColumnDto } from '@/api/types';
import { t } from '@/shared/i18n';
import {
  createCellBindings,
  type CellBinding,
  type CreateCellBindingsRequest,
  type CreateCellBindingsResult,
} from './bindingApi';

/**
 * ✎ D-603 step 8: model of the cell-to-PI binding dialog — what we bind (`BindingTarget`), monthly columns,
 * per-month refusals and a dry run (`dryRun`) of row M1..M12.
 *
 * ⚠ No React and no Mantine: this module (and `bindingTarget`) is imported by the document grid when it attaches the action — nothing heavy
 * must get into the grid chunk.
 */

/** Column of a template table that a binding can address. */
export interface BindingMonthColumn {
  readonly id: number;
  readonly code: string;
  /** `null` — the column has no month: a cell of the month of its row or of the whole year. */
  readonly monthNumber: number | null;
  /** The column is computed by a formula — the server refuses with `bindingTargetIsFormula`. */
  readonly isFormula: boolean;
  /** The column is numeric (`Decimal`/`Int`) — otherwise `bindingTargetNotNumeric`. */
  readonly isNumeric: boolean;
}

/** What the dialog opens: a table row (and possibly the clicked cell) or an existing binding to edit. */
export interface BindingTarget {
  readonly tableDefId: number;
  readonly rowKey: string;
  /** Row label; none — the key. */
  readonly rowLabel?: string | null | undefined;
  /** All monthly columns of the table (M1..M12); for a cell without a month column — its column alone. */
  readonly monthColumns: readonly BindingMonthColumn[];
  /** The clicked cell; `null` — a row action (then always M1..M12). */
  readonly columnDefId?: number | null | undefined;
  /** Existing binding — edit mode (`PUT`/`DELETE`). */
  readonly binding?: CellBinding | null | undefined;
  /** Current bindings of the table — to show occupied months before the request. */
  readonly existing?: readonly CellBinding[] | undefined;
  /** Tag substituted in advance (grid, reopening); a person can change it. */
  readonly initialSource?: { readonly sourceEntityId: number; readonly sourceField: string } | undefined;
}

/** Refusal for one month: the server catalog key and the ready text. */
export interface MonthConflict {
  readonly columnDefId: number;
  readonly messageKey: string;
  readonly text: string;
}

const NumericTypes: readonly string[] = ['Decimal', 'Int'];
const FormulaTypes: readonly string[] = ['Formula', 'Calculated'];

/** Monthly columns of the template in month order. */
export function monthColumnsOf(columns: readonly TemplateColumnDto[]): BindingMonthColumn[] {
  return columns
    .filter((c) => c.isMonthColumn === true && typeof c.monthNumber === 'number' && c.monthNumber >= 1 && c.monthNumber <= 12)
    .map((c) => ({
      id: c.id,
      code: c.code,
      monthNumber: c.monthNumber as number,
      isFormula: c.formulaExpression !== null || FormulaTypes.includes(c.dataType),
      isNumeric: NumericTypes.includes(c.dataType),
    }))
    .sort((a, b) => (a.monthNumber ?? 0) - (b.monthNumber ?? 0));
}

/** Entered numeric columns without a month: a table kept once a year binds their cells one by one (`CellBindingSupportDto.yearCells`). */
export function yearColumnsOf(columns: readonly TemplateColumnDto[]): BindingMonthColumn[] {
  return columns
    .filter(
      (c) =>
        c.isMonthColumn !== true &&
        (c.formulaExpression ?? null) === null &&
        !FormulaTypes.includes(c.dataType) &&
        NumericTypes.includes(c.dataType),
    )
    .map((c) => ({ id: c.id, code: c.code, monthNumber: null, isFormula: false, isNumeric: true }));
}

/** Columns the dialog will send: the whole row or only the clicked cell. */
export function targetColumns(target: BindingTarget, applyToRow: boolean): BindingMonthColumn[] {
  const clicked = target.columnDefId ?? null;
  if (applyToRow || clicked === null) return [...target.monthColumns];

  return target.monthColumns.filter((c) => c.id === clicked);
}

/**
 * Text of the refusal about a column — by server catalog key.
 *
 * ⚠ Each key is a literal (the guard `EndpointCoverageTests` sees only literals in `t(…)`); unknown — `null`.
 */
export function conflictText(messageKey: string, params: Record<string, string | number>): string | null {
  switch (messageKey) {
    case 'err.ECR-INT-0409.bindingTargetIsFormula':
      return t('err.ECR-INT-0409.bindingTargetIsFormula', params);
    case 'err.ECR-INT-0409.bindingTargetHasLegacyMap':
      return t('err.ECR-INT-0409.bindingTargetHasLegacyMap', params);
    case 'err.ECR-INT-0409.bindingCellTaken':
      return t('err.ECR-INT-0409.bindingCellTaken', params);
    case 'err.ECR-INT-0409.cellFilledByFormula':
      return t('err.ECR-INT-0409.cellFilledByFormula', params);
    case 'err.ECR-INT-0409.cellFilledByRowWindow':
      return t('err.ECR-INT-0409.cellFilledByRowWindow', params);
    case 'err.ECR-INT-0422.bindingNotMonthColumn':
      return t('err.ECR-INT-0422.bindingNotMonthColumn', params);
    case 'err.ECR-INT-0422.bindingTargetNotNumeric':
      return t('err.ECR-INT-0422.bindingTargetNotNumeric', params);
    default:
      return null;
  }
}

function conflict(column: BindingMonthColumn, messageKey: string, rowKey: string): MonthConflict {
  return { columnDefId: column.id, messageKey, text: conflictText(messageKey, { column: column.code, rowKey }) ?? messageKey };
}

/**
 * Refusals known BEFORE the request: a formula, a non-numeric column, the cell is already occupied by a current binding. The same keys as in
 * the server — the server checks everything itself anyway (`dryRun`).
 */
export function localConflicts(target: BindingTarget, columns: readonly BindingMonthColumn[]): Map<number, MonthConflict> {
  const taken = new Set(
    (target.existing ?? []).filter((b) => b.isActive && b.rowKey === target.rowKey).map((b) => b.columnDefId),
  );
  const found = new Map<number, MonthConflict>();
  for (const column of columns) {
    if (column.isFormula) found.set(column.id, conflict(column, 'err.ECR-INT-0409.bindingTargetIsFormula', target.rowKey));
    else if (!column.isNumeric) found.set(column.id, conflict(column, 'err.ECR-INT-0422.bindingTargetNotNumeric', target.rowKey));
    else if (taken.has(column.id)) found.set(column.id, conflict(column, 'err.ECR-INT-0409.bindingCellTaken', target.rowKey));
  }

  return found;
}

/** Row check summary: which months will pass, which are refused and why. */
export interface RowCheck {
  /** Columns that passed the dry run. */
  readonly ok: readonly BindingMonthColumn[];
  readonly conflicts: ReadonlyMap<number, MonthConflict>;
  /** Dry-run response (anchor mapping, bounds, column summary); `null` — no request or the refusal is not about a column. */
  readonly result: CreateCellBindingsResult | null;
  /** A refusal not about a column (table Q-17, window, row, right) — show as an error. */
  readonly error: unknown;
}

/**
 * Dry run of a row with a per-month refusal breakdown — ONE request.
 *
 * ✎ D-603 (tail A): on `dryRun` the server checks all columns and returns a summary of each (`columns`), so retries
 * without the refused column are gone. Refusals known in advance (`known`: formula, non-numeric, occupied) do not go into the request.
 */
export async function checkRow(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  columns: readonly BindingMonthColumn[],
  known: ReadonlyMap<number, MonthConflict>,
): Promise<RowCheck> {
  const conflicts = new Map(known);
  const remaining = columns.filter((c) => !conflicts.has(c.id));
  if (remaining.length === 0) return { ok: [], conflicts, result: null, error: null };

  let result: CreateCellBindingsResult;
  try {
    result = await createCellBindings({ ...base, columnDefIds: remaining.map((c) => c.id), dryRun: true });
  } catch (error) {
    return { ok: [], conflicts, result: null, error };
  }

  for (const check of result.columns) {
    const column = remaining.find((c) => c.id === check.columnDefId);
    if (check.ok || column === undefined) continue;

    const messageKey = check.messageKey ?? check.errorCode ?? '';
    conflicts.set(column.id, {
      columnDefId: column.id,
      messageKey,
      text: conflictText(messageKey, { ...(check.params ?? {}) }) ?? messageKey,
    });
  }

  return { ok: remaining.filter((c) => !conflicts.has(c.id)), conflicts, result, error: null };
}

/** Row binding request — columns that passed the check, without `dryRun`. */
export function createRequestOf(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  ok: readonly BindingMonthColumn[],
): CreateCellBindingsRequest {
  return { ...base, columnDefIds: ok.map((c) => c.id), dryRun: false };
}

/**
 * ✎ integ-pi-binding-next AC-2 (tester b88): a row's bindings with the same tag, aggregation and window are one group in the
 * list (12 nearly identical lines per table row read as noise). Order: row, then tag; months inside by number.
 */
export interface BindingGroup {
  readonly key: string;
  readonly rowKey: string;
  readonly bindings: readonly CellBinding[];
}

/** Group key: row, entity and tag, aggregation, series shape, window (all six boundaries). */
export function bindingGroupKey(b: CellBinding): string {
  const w = b.window;
  return [
    b.rowKey,
    b.sourceEntityId,
    b.sourceField,
    b.aggregation,
    b.isStep ? 1 : 0,
    w.kind,
    w.startMonthOffset,
    w.startDay,
    w.startHour,
    w.endMonthOffset,
    w.endDay,
    w.endHour,
  ].join('|');
}

/** Groups the table's bindings (see `BindingGroup`). */
export function groupBindings(list: readonly CellBinding[]): BindingGroup[] {
  const groups = new Map<string, CellBinding[]>();
  for (const b of list) {
    const key = bindingGroupKey(b);
    const group = groups.get(key);
    if (group === undefined) groups.set(key, [b]);
    else group.push(b);
  }

  return [...groups.entries()]
    .map(([key, bindings]) => ({
      key,
      rowKey: bindings[0]!.rowKey,
      bindings: [...bindings].sort((a, b) => (a.monthNumber ?? 0) - (b.monthNumber ?? 0)),
    }))
    .sort(
      (a, b) =>
        a.rowKey.localeCompare(b.rowKey) ||
        a.bindings[0]!.sourceField.localeCompare(b.bindings[0]!.sourceField) ||
        a.key.localeCompare(b.key),
    );
}

/** The group's months in short: continuous ranges "M1–M6", single ones "M9"; without a month number, the column code. */
export function monthsSummary(bindings: readonly CellBinding[]): string {
  const months = bindings
    .map((b) => b.monthNumber)
    .filter((m): m is number => typeof m === 'number')
    .sort((a, b) => a - b);
  const parts: string[] = [];
  let start: number | null = null;
  let prev: number | null = null;
  const flush = (): void => {
    if (start !== null && prev !== null) parts.push(start === prev ? `M${start}` : `M${start}–M${prev}`);
  };
  for (const m of months) {
    if (prev !== null && m === prev + 1) {
      prev = m;
      continue;
    }
    flush();
    start = m;
    prev = m;
  }
  flush();

  return [...parts, ...bindings.filter((b) => typeof b.monthNumber !== 'number').map((b) => b.columnCode)].join(', ');
}
