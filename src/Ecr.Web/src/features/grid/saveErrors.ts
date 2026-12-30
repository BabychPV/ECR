import { EcrApiError, type RequiredInputCell } from '@/api/client';
import type { TableSliceDto } from '@/api/types';
import type { PendingEdit } from './useCellPatch';
import { problemText } from '@/shared/ui/problemText';
import { decide, denyText, dependentMonthsDetail, type DependentMonthsBlock } from './permissions';
import { columnIndexOf } from './rowIndex';
import { t } from '@/shared/i18n';
import { isStructureChanged, isTypedBeforeMove } from '@/shared/polling/movingReads';

/**
 * What of a save failure can be shown to the person (`FR-14.9a`).
 *
 * ⛔ Not `error.message`: that is `detail ?? title` WITHOUT language handling, i.e. for a
 * failure without `messageKey` - a developer's sentence in Ukrainian, which the product
 * does not have (`D-95`). The detail is taken only if localized by the server, otherwise - the
 * problem name from the catalog (`problemText`).
 */
export function refusalText(error: unknown): string {
  const shown = problemText(error);

  return shown.detail ?? shown.title;
}

/**
 * Cells a specific save failure concerns (Q-30x, High).
 *
 * ⛔ Before this fix the real failure reason (for example `Column "C1"
 * expects a number.` - `ECR-CELL-0422`) reached the client correctly but was never
 * shown: the toolbar drew only the placeholder "NOT SAVED — SEE THE ERROR
 * ABOVE", while the text itself got lost in an unhandled promise rejection
 * (`Uncaught (in promise)`), visible only in the developer console, not to the
 * operator. `DocumentGrid.save` shows `refusalText(error)` in an `Alert` - this
 * function decides the SECOND part: which exact cell to highlight with a marker
 * analogous to `.ecr-cell-needs-input` (Q-306, DOCUX L2).
 *
 * ⚠ The server returns the reason in two forms, and both are REAL data, not a
 * guess:
 *
 *  1. Batch business validation (`PatchCellsHandler.EnsureValidationPasses`,
 *     `ECR-CELL-0422`/`ECR-CALC-0437`) puts a ready list `cells:
 *     [{rowKey, columnCode, ruleCode, message}]` - the same extension that
 *     `EcrApiError.requiredInputCells` already reads for `ECR-CALC-0437`.
 *  2. A cell value read failure (`CellValueReader.Mismatch`,
 *     also `ECR-CELL-0422`, the one behind "Column "C1" expects a
 *     number.") happens EARLIER, before the row list is assembled, and carries only
 *     `columnCode` - no `rowKey`. The row here is NOT guessed but taken from the
 *     cells the client ITSELF just tried to write with this very patch
 *     (`attempted`): this is data we already have, not invented.
 *
 * ⛔ If neither form is present (a third error code this function does not
 * know), an empty list is returned: better NO marker on a cell than a
 * marker on a cell the failure might not concern at all.
 */
export function cellsOfSaveError(
  error: EcrApiError,
  attempted: readonly PendingEdit[],
): readonly RequiredInputCell[] {
  const cells = error.problem.extensions2?.['cells'];
  if (Array.isArray(cells)) {
    return cells as RequiredInputCell[];
  }

  const columnCode = error.problem.extensions2?.['columnCode'];
  if (typeof columnCode !== 'string') {
    return [];
  }

  return attempted
    .filter((edit) => edit.columnCode === columnCode)
    .map((edit) => ({
      rowKey: edit.rowKey,
      columnCode,
      ruleCode: error.problem.errorCode,
      message: refusalText(error),
    }));
}

/** Failure reason for one named cell (D2, Land acceptance 12.10). */
export interface RejectedCellReason {
  readonly rowKey: string;
  readonly columnCode: string;
  readonly message: string;
}

/**
 * Maximum number of reasons the save banner shows; the rest - "…".
 */
export const SaveErrorReasonsLimit = 5;

/**
 * Reasons the server named in the failure body (`cells[].message`, `ECR-CELL-0422`).
 *
 * ⛔ D2: the banner said only "Validation rejected the save: 1 cell(s) with an error" -
 * the rule ("Value must be <= 672") arrived in the body but was not shown. Only cells
 * with a column name and non-empty text are taken; identical pairs are merged.
 */
export function rejectedCellReasons(error: unknown): readonly RejectedCellReason[] {
  if (!(error instanceof EcrApiError)) return [];

  const cells = error.problem.extensions2?.['cells'];
  if (!Array.isArray(cells)) return [];

  const seen = new Set<string>();
  const result: RejectedCellReason[] = [];

  for (const raw of cells as unknown[]) {
    if (typeof raw !== 'object' || raw === null) continue;
    const { rowKey, columnCode, message } = raw as Record<string, unknown>;
    if (typeof columnCode !== 'string' || typeof message !== 'string' || message.trim().length === 0) continue;

    const row = typeof rowKey === 'string' ? rowKey : '';
    const key = `${row}:${columnCode}:${message}`;
    if (seen.has(key)) continue;

    seen.add(key);
    result.push({ rowKey: row, columnCode, message });
  }

  return result;
}

/**
 * Reasons for a `403 ECR-ACCS-0403 deniedCells` failure by cell (live pass 10.11).
 *
 * ⛔ The banner said only "Cells you may not edit in this batch: 1. Reason for the first: CalculatedCell" - without column and
 * row, with a technical reason name. The server does not list cells (only `deniedCount` and the first's `reason`), so:
 *  - batch cells the grid itself considers denied (`decide`) - with the text of its own reason (the same as in the tooltip
 *    of the grey cell);
 *  - otherwise, if the batch has exactly one cell - that one, with the server reason text (`denyText(reason)`);
 *  - otherwise nothing: better no list than to name a cell the failure might not concern.
 */
export function deniedCellReasons(
  error: unknown,
  attempted: readonly PendingEdit[],
  slice: TableSliceDto | undefined,
): readonly RejectedCellReason[] {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-ACCS-0403') return [];

  const reason = error.problem.extensions2?.['reason'];
  // ⚠ `ConfirmationRequired` is not a ban but a request to confirm (a separate dialog, `#43`).
  if (typeof reason !== 'string' || reason === 'ConfirmationRequired') return [];

  if (slice !== undefined) {
    const columns = columnIndexOf(slice);
    const local = attempted.flatMap((edit) => {
      const column = columns.get(edit.columnCode);
      if (column === undefined) return [];

      const decision = decide(slice, edit.rowKey, column);

      return decision.editable ? [] : [{ rowKey: edit.rowKey, columnCode: edit.columnCode, message: decision.hint }];
    });
    if (local.length > 0) return local;
  }

  const [only] = attempted;
  if (attempted.length !== 1 || only === undefined) return [];

  const text = denyText(reason) ?? refusalText(error);
  // ✎ B79 (quiz 16.11): a failure for approved months names the sheets and months (`sheets` of the failure).
  const detail = reason === 'DependentMonthsLocked' ? dependentMonthsDetail(dependentSheetsOf(error)) : '';

  return [{ rowKey: only.rowKey, columnCode: only.columnCode, message: detail === '' ? text : `${text} ${detail}` }];
}

/**
 * ✎ B79 (quiz 16.11): `sheets` of a `DependentMonthsLocked` failure - `[{ sheetCode, months }]`; malformed items
 * are dropped, a missing field means empty (the re-check under sheet locks does not know the reader sheets).
 */
export function dependentSheetsOf(error: unknown): readonly DependentMonthsBlock[] {
  const raw = error instanceof EcrApiError ? error.problem.extensions2?.['sheets'] : undefined;
  if (!Array.isArray(raw)) return [];

  return (raw as unknown[]).flatMap((item) => {
    if (typeof item !== 'object' || item === null) return [];
    const { sheetCode, months } = item as Record<string, unknown>;
    if (typeof sheetCode !== 'string' || !Array.isArray(months)) return [];

    return [{ sheetCode, months: (months as unknown[]).filter((m): m is number => typeof m === 'number') }];
  });
}

/** How many cells were rejected (`deniedCount` of the failure), otherwise - how many were named. */
export function deniedCountOf(error: unknown, named: number): number {
  const raw = error instanceof EcrApiError ? error.problem.extensions2?.['deniedCount'] : undefined;
  const count = typeof raw === 'string' || typeof raw === 'number' ? Number(raw) : Number.NaN;

  return Number.isInteger(count) && count > 0 ? count : named;
}

/** An edit that is not sent, with the reason for the person. */
interface BlockedEdit {
  readonly edit: PendingEdit;
  readonly message: string;
  /** Typed before a move to another version: «save again» sends it under the titles shown now. */
  readonly former?: true;
  readonly scope: 'cell';
}

/**
 * Edits of computed cells (`Formula`/`Calculated`) that the grid does not allow writing (`decide` → `CalculatedCell`).
 *
 * ⛔ The server rejects such a `PATCH` as a WHOLE batch (`403 deniedCells`) - together with the correct edits next to it. An edit
 * could get here bypassing the editor (browser restore, a cell of a fresh dynamic row before the slice arrives),
 * so before sending it is separated: it stays marked and unsaved, with a reason, and does not go to the server.
 * ⚠ A manual formula value (`D-461`, `overridesFormula`) is allowed by `decide` - this does not affect it.
 *
 * F381: an edit typed before a move (`isTypedBeforeMove`) stays here the same way, or it would take the others of its batch with it.
 *
 * @returns `summary` - the line above the table about what is not sent.
 */
export function computedEditsOf(
  slice: TableSliceDto | undefined,
  edits: readonly PendingEdit[],
): { readonly send: PendingEdit[]; readonly blocked: BlockedEdit[]; readonly summary: string } {
  if (slice === undefined) return { send: [...edits], blocked: [], summary: '' };

  const columns = columnIndexOf(slice);
  const send: PendingEdit[] = [];
  const blocked: BlockedEdit[] = [];

  for (const edit of edits) {
    if (isTypedBeforeMove(slice, edit)) {
      blocked.push({ edit, message: t('grid.typedBeforeMove'), scope: 'cell', former: true });
      continue;
    }

    const column = columns.get(edit.columnCode);
    const computed = column !== undefined && (column.dataType === 'Formula' || column.dataType === 'Calculated');
    const decision = computed ? decide(slice, edit.rowKey, column) : null;

    if (decision !== null && decision.reason === 'CalculatedCell') blocked.push({ edit, message: decision.hint, scope: 'cell' });
    else send.push(edit);
  }

  const count = blocked.length;

  return { send, blocked, summary: t(blocked.every((mark) => mark.former) ? 'grid.typedBeforeMove' : 'grid.deniedCellsSummary', { count }) };
}

/**
 * Which edits of the batch to HOLD after a failure (`V-01`) - and whether to hold at all.
 *
 * ⛔ Only failures that a retry will NOT cure are held: an invalid value
 * (`422`), a ban (`403`), a bad request (`400`) and a row version conflict
 * (`409`). Network, `5xx`, `429`, `401` and `409 ECR-DOC-4091 lockTimeout` are transient: the next batch must carry the
 * same edits, and holding them would mean dropping correct data because of a
 * connection failure.
 *
 * ⛔ `409` was NOT held until now - and the conflicting edit (with an old `baseVersion`)
 * went with every following batch, which the server again rejected as a whole: the
 * same class as `V-01`. Now it is held until the person resolves it
 * (Retry or a new cell edit). The conflict behavior for the person - the list of
 * discrepancies (`useCellPatch`, `BE-06`) - is unchanged.
 *
 * ⚠ If a cell is named - exactly that one is held (`cellsOfSaveError`). If none
 * of the sent ones is named - the WHOLE batch is held: otherwise it would go again
 * whole and fail again, i.e. exactly the blockade this fixes. This way every
 * failure marks at least one edit, and the retry of the rest (`scheduleAutosave` in
 * the caller) is guaranteed to converge.
 *
 * ⚠ `ECR-CALC-0437` is a ROW failure (another required cell is missing), so
 * the edits of the named rows are held, and any new edit of the same
 * row releases them (`scope: 'row'`, `putPendingEdit`).
 */
export function rejectionMarksOf(
  error: unknown,
  attempted: readonly PendingEdit[],
): readonly { edit: PendingEdit; message: string; scope: 'cell' | 'row'; requiredValue?: true; former?: true }[] {
  if (!(error instanceof EcrApiError)) return [];
  // ⛔ AN-123 (`R1-03`/`R2-01`): `409 ECR-DOC-4091 lockTimeout` is transient, like `5xx`:
  // before N-3 the same lock wait yielded `500`, and edits stayed
  // eligible for sending. Holding them would mean that nothing is delivered on its own after
  // the lock is released. Retry with backoff - `holdRejectedEdits`.
  if (error.isTransientBusy) return [];
  // F381: nothing of the batch was saved, and none of it goes by itself: its columns may mean something else now.
  if (isStructureChanged(error)) return attempted.map((edit) => ({ edit, message: refusalText(error), scope: 'cell' as const, former: true as const }));
  if (![400, 403, 409, 422].includes(error.problem.status) && !error.isRequiredInputMissing) return [];

  if (error.isConflict) {
    // ⚠ Conflicting cells are named; if none of the sent ones is named - the whole batch
    // (a version conflict concerns the row, and without a list it is unknown whose cell).
    const conflicts = error.conflicts as { rowKey?: unknown; columnCode?: unknown }[];
    const conflicted = new Set(
      conflicts.map((conflict) => `${String(conflict.rowKey)}:${String(conflict.columnCode)}`),
    );

    // ⛔ AN-104 (`D1-01`): `*` is a discrepancy of the WHOLE row (the server did not
    // name the cells). Exactly this row's edits are held, not the whole batch: edits
    // of other rows were not touched by the conflict, and holding them would stop
    // saving that nothing prevents.
    const wholeRows = new Set(
      conflicts
        .filter((conflict) => conflict.columnCode === '*')
        .map((conflict) => String(conflict.rowKey)),
    );
    const hit = attempted.filter(
      (edit) => conflicted.has(`${edit.rowKey}:${edit.columnCode}`) || wholeRows.has(edit.rowKey),
    );

    return (hit.length > 0 ? hit : attempted).map((edit) => ({
      edit,
      message: refusalText(error),
      scope: 'cell' as const,
    }));
  }

  if (error.isRequiredInputMissing) {
    const rows = new Set(error.requiredInputCells.map((cell) => cell.rowKey));
    const inRows = attempted.filter((edit) => rows.has(edit.rowKey));

    return (inRows.length > 0 ? inRows : attempted).map((edit) => ({
      edit,
      message: refusalText(error),
      scope: 'row' as const,
    }));
  }

  const named = new Map(
    cellsOfSaveError(error, attempted).map((cell) => [`${cell.rowKey}:${cell.columnCode}`, cell.message]),
  );
  const hit = attempted.filter((edit) => named.has(`${edit.rowKey}:${edit.columnCode}`));

  return (hit.length > 0 ? hit : attempted).map((edit) => ({
    edit,
    message: named.get(`${edit.rowKey}:${edit.columnCode}`) ?? refusalText(error),
    scope: 'cell' as const,
    ...(isRequiredValueRefusal(error, edit) ? { requiredValue: true as const } : {}),
  }));
}

/**
 * Whether the server refused exactly the empty value of this cell. The check of the column itself answers with this code, and for
 * an empty value it checks only that the column is required (`ColumnDef.Validate`); a rule of the template has a code of its own.
 */
function isRequiredValueRefusal(error: EcrApiError, edit: PendingEdit): boolean {
  const cells = error.problem.extensions2?.['cells'];
  if (!Array.isArray(cells)) return false;

  const ofCell = (cells as RequiredInputCell[]).filter((cell) => cell.rowKey === edit.rowKey && cell.columnCode === edit.columnCode);

  return ofCell.length > 0 && ofCell.every((cell) => cell.ruleCode === ColumnCheckCode);
}

const ColumnCheckCode = 'ECR-CELL-0422';
