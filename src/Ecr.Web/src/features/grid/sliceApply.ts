import type { PatchCellsRequest, PatchCellsResponse, RowDto, TableSliceDto } from '@/api/types';

/**
 * Applying a `PATCH` response to an already-read slice (`CL-01`,
 * `DIRECTIVE-14-ARCH.md` §3.5).
 *
 * ⛔ What is fixed here. After **every** successful save `useCellPatch`
 * did `invalidateQueries(['table-slice', id, period])` — so
 * autosave cost a `PATCH` **plus the heaviest `GET` of the system**
 * (`GetTableSliceHandler`, budget p95 1.5 s at 500×60). With autosave
 * every 500 ms a single operator caused up to two full slice reads per second.
 *
 * ⛔ And that `GET` did not even reach its goal. Recalculation is queued and runs
 * ASYNCHRONOUSLY (`PatchCellsHandler` → `EnqueueAsync`), so the response to the
 * immediate refetch mostly arrived EARLIER than it — with the old
 * computed values. That is, we paid the most expensive request of the system for data
 * that has to be re-read anyway.
 *
 * ⚠ Everything that must be shown at once is already in the response and in the request itself:
 * the operator's own values (what they typed) and the new `rowVersions`. Rounding
 * on paste is also already accounted for — `rounding.ts` rounds BEFORE sending, so the
 * request holds exactly the number that went to the server (`FR-9.16c`, `D-116`).
 *
 * ⚠ Computed columns are NOT updated this way, and this is stated honestly, not
 * hidden: they are brought by the recalculation, which the client can follow only
 * when `PatchCellsResponse` carries a job identifier. Currently the contract
 * does not have it (`schema.d.ts`: `appliedCells`, `rowVersions`, `validation` — and
 * nothing else), so the second half of `CL-01` is a server change and a separate plan item.
 */

/**
 * A new slice with the batch's edits applied.
 *
 * ⚠ Returns a **new** object (and new objects only for the affected rows):
 * TanStack Query compares references, and an in-place mutation would leave the grid with
 * the same data on screen.
 *
 * ⚠ A row that is not in the slice (creating a dynamic-table row) is silently
 * skipped: the response has no `ordinal`, `rowKind` or label, and
 * an invented row in the grid is worse than a row that appears after
 * re-reading (`DocumentGrid` does it itself, `addRow.onSuccess`).
 */
export function applyPatchToSlice(
  slice: TableSliceDto,
  request: PatchCellsRequest,
  response: PatchCellsResponse,
  // ✎ D-461: who set the manual value (name from `/me`) and when — for the tooltip until the slice is re-read.
  author: string | null = null,
  now: Date = new Date(),
): TableSliceDto {
  // ⚠ We do not touch a foreign slice: the batch is addressed to a table instance, and
  // applying it to a neighbouring one would show numbers in the wrong
  // table. A cheap check that catches a call error, not a data error.
  if (slice.tableInstanceId !== request.tableInstanceId) return slice;

  const byRowKey = new Map(request.rows.map((row) => [row.rowKey, row] as const));
  if (byRowKey.size === 0) return slice;

  // HSE401: preview of row-local formulas (`computedCells`) - derived columns (Component/Phase by code) appear
  // at once; the background recalculation remains the truth and will overwrite them with the same value.
  const computedByRow = new Map<string, NonNullable<PatchCellsResponse['computedCells']>>();
  for (const cell of response.computedCells ?? []) {
    const list = computedByRow.get(cell.rowKey) ?? [];
    list.push(cell);
    computedByRow.set(cell.rowKey, list);
  }

  // ✎ D-603: on returning to PI the server writes, in the SAME transaction, the last PI value (`SourceRestored`), so
  // the cell shows it at once (it is already in the slice, `sourceCells`), not emptiness until the re-read.
  const piRestored = piRestoresOf(slice, request);

  let changed = false;

  const rows = slice.rows.map((row) => {
    const patched = byRowKey.get(row.rowKey);
    if (patched === undefined) return row;

    changed = true;

    return {
      ...row,
      cells: applyComputed(
        applyComputed(applyCells(row.cells, patched.cells), computedByRow.get(row.rowKey)),
        piRestored.get(row.rowKey),
      ),

      // ⚠ The version is FROM THE RESPONSE, and only if the server named it. Keeping the old one
      // would mean the next patch of the same row goes with the old
      // `baseVersion` and gets 409 on its own changes — the same conflict
      // with itself that `useCellPatch` warns about.
      rowVersion: response.rowVersions[row.rowKey] ?? row.rowVersion,
    } satisfies RowDto;
  });

  if (!changed) return slice;

  const info = slice.formulaOverride;
  if (info === null || info === undefined) return { ...slice, rows };

  return { ...slice, rows, formulaOverride: withManualCells(info, request, author, now) };
}

/**
 * ✎ D-603: batch cells that return to PI (deleting in a manual cell with a binding) → the PI value from the slice.
 * There is no PI value yet — there is no cell here (it stays empty, as on the server).
 */
function piRestoresOf(
  slice: TableSliceDto,
  request: PatchCellsRequest,
): Map<string, { columnCode: string; value: unknown }[]> {
  const result = new Map<string, { columnCode: string; value: unknown }[]>();
  const sources = slice.sourceCells;
  const manual = slice.formulaOverride?.manualCells;
  if (sources === null || sources === undefined || manual === undefined) return result;

  for (const row of request.rows) {
    for (const cell of row.cells) {
      if (!(cell.isEmpty || cell.value === null || cell.value === undefined)) continue;

      const key = `${row.rowKey}:${cell.columnCode}`;
      const value = sources[key]?.piValue;
      if (manual[key] === undefined || value === null || value === undefined) continue;

      const list = result.get(row.rowKey) ?? [];
      list.push({ columnCode: cell.columnCode, value });
      result.set(row.rowKey, list);
    }
  }

  return result;
}

/**
 * ✎ D-461: manual-value marks after the batch — the same as what the server wrote: a value with a reason is manual,
 * deleting in a manual cell — the formula is restored (the mark is removed; the number comes with the recalculation).
 */
function withManualCells(
  info: NonNullable<TableSliceDto['formulaOverride']>,
  request: PatchCellsRequest,
  author: string | null,
  now: Date,
): NonNullable<TableSliceDto['formulaOverride']> {
  let manual: typeof info.manualCells | null = null;
  let cells = info.overridableCells;

  for (const row of request.rows) {
    for (const cell of row.cells) {
      const key = `${row.rowKey}:${cell.columnCode}`;
      const reason = cell.overrideReason;

      if (typeof reason === 'string' && !cell.isEmpty && cell.value !== null && cell.value !== undefined) {
        manual ??= { ...info.manualCells };
        // ✎ D-603: the grid recognises manual-instead-of-PI by the binding (`sourceCells`); `source`/`piValue` come with the re-read slice.
        const lost = info.manualCells[key]?.source === 'None';
        manual[key] = { reason, setBy: author, setAt: now.toISOString(), ...(lost ? { source: 'None' } : {}) };
        continue;
      }

      if ((cell.isEmpty || cell.value === null || cell.value === undefined) && key in (manual ?? info.manualCells)) {
        manual ??= { ...info.manualCells };
        // Point 61: no formula fills the cell any more, so once it is cleared the server does not open it again.
        if (manual[key]?.source === 'None') cells = cells.filter((open) => open !== key);
        delete manual[key];
      }
    }
  }

  return manual === null ? info : { ...info, overridableCells: cells, manualCells: manual };
}

/** HSE401: values of the view's computed cells over the row (`null` - the cell is cleared). */
function applyComputed(
  cells: Record<string, unknown>,
  computed: readonly { columnCode: string; value?: unknown }[] | undefined,
): Record<string, unknown> {
  if (computed === undefined || computed.length === 0) return cells;

  const next = { ...cells };
  for (const cell of computed) next[cell.columnCode] = cell.value ?? null;

  return next;
}

/**
 * Cell values of the row after the batch.
 *
 * ⛔ The three different `R-B4` intents are distinguished here too, because otherwise local
 * application would diverge from what the server wrote:
 *   • `isEmpty: true` — **explicit emptiness**: the key is present with value `null`;
 *   • `value: null` without `isEmpty`, or text of only spaces (`CellValueReader.Read`) — **erase**: no key at all;
 *   • the rest — the value as is.
 * The difference between "deliberately empty here" and "not filled in" is visible in the grid
 * (`emptiness.ts`) and in the sheet output, so they cannot be merged even in the cache.
 */
function applyCells(
  current: Record<string, unknown>,
  cells: PatchCellsRequest['rows'][number]['cells'],
): Record<string, unknown> {
  const next: Record<string, unknown> = { ...current };

  for (const cell of cells) {
    if (cell.isEmpty) {
      next[cell.columnCode] = null;
      continue;
    }

    if (cell.value === null || cell.value === undefined || (typeof cell.value === 'string' && cell.value.trim() === '')) {
      delete next[cell.columnCode];
      continue;
    }

    next[cell.columnCode] = cell.value;
  }

  return next;
}
