import { createElement } from 'react';
import { notifications } from '@mantine/notifications';
import type { TableSliceDto } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import type { PendingEdit } from './cellPatchRequest';
import { withKnownVersions } from './knownVersions';
import { cellKey, currentDocumentId, pendingSlice, subscribePending, wasSent } from './pendingStore';

/*
 * ⛔ PSS-17 (human decision #12, 20.11): a batch of edits larger than the server ceiling is SPLIT into parts instead of being
 * rejected. Until then a paste (fill, Undo of a large paste, accumulated autosave) went as ONE `PATCH`, and
 * the server answered `422 ECR-REQ-0422 patchTooLarge` for the whole batch — with no way at all to save such a batch.
 *
 * ⚠ A separate module, not in `DocumentGrid.tsx`: BOTH slice savers split — the grid (`save`) and the document
 * on behalf of an unmounted grid (`autosave.ts`, `saveOrphanSlice`); if they diverged, "over the ceiling" would be saved only
 * from the screen. The module is in the document page's static graph (like `autosave.ts`), so it pulls in only cheap things.
 *
 * ⚠ What is NOT here. Validation of the whole paste happens before the first part, as before, and not in this module: `planPaste` (rights,
 * "the system calculates", ambiguous numbers — the whole buffer or nothing), the manual-value reason dialogs and
 * confirmation (one per batch), `computedEditsOf` in the saver (computed cells — before the split). The batch
 * arrives here already validated; the parts only carry it.
 */

/**
 * Ceiling of cells per `PATCH …/cells` — a mirror of `PatchCellsRequest.MaxCells` (`WR-11`).
 *
 * ⚠ The ceiling is not exposed in the contract (OpenAPI) — only in the failure text (`err.ECR-REQ-0422.patchTooLarge`, `max`).
 * So — one constant here, and both the split and the guard in tests take it (`patchParts.test.ts`, reads the `.cs`).
 */
export const PatchCellsMaxCells = 50_000;

/**
 * Splits the slice's edits into parts of ≤ `max` cells.
 *
 * ⚠ A row is not broken up while it fits: the row version (`baseVersion`) is one per request row, and a row torn
 * between parts would require the version from the previous part's response. Only a row LARGER than the ceiling (a theoretical
 * case — tens of columns) is cut — its next part takes the version from the cache (`saveInParts`).
 *
 * ⚠ Such a row, if it is NEW (`baseVersion: null` — creation, R-B2), will go in the second part with `null` too, if
 * the first one's response has not yet put it into the slice cache (`withKnownVersions` keeps the edit's version when the row is not
 * in the cache). The server then answers with a conflict on "creating" an already created row — and this is an honest stop, not a silent
 * write: the rest stays unsaved with Retry. At ~60 columns per row this case is three orders of magnitude away.
 *
 * ⚠ A batch within the ceiling is returned as ONE part and the same array — the request does not differ from what
 * went before the split.
 */
export function splitIntoParts(edits: readonly PendingEdit[], max: number = PatchCellsMaxCells): PendingEdit[][] {
  if (edits.length <= max) return edits.length === 0 ? [] : [[...edits]];

  const rows = new Map<string, PendingEdit[]>();
  for (const edit of edits) {
    const row = rows.get(edit.rowKey);
    if (row === undefined) rows.set(edit.rowKey, [edit]);
    else row.push(edit);
  }

  const parts: PendingEdit[][] = [];
  let current: PendingEdit[] = [];

  for (const row of rows.values()) {
    if (current.length + row.length > max && current.length > 0 && row.length <= max) {
      parts.push(current);
      current = [];
    }

    // A row larger than the ceiling — in portions: we fill the current part up to the ceiling and move to the next.
    let rest = row;
    while (current.length + rest.length > max) {
      const room = max - current.length;
      current.push(...rest.slice(0, room));
      rest = rest.slice(room);
      parts.push(current);
      current = [];
    }
    current.push(...rest);
  }

  if (current.length > 0) parts.push(current);

  return parts;
}

/**
 * What happened to one part.
 *
 * - `saved` — the server accepted;
 * - `refused` — rejection (the reason has already been shown by the saver: grid banner or toast);
 * - `waiting` — "data busy", the retry is already scheduled (`scheduleBusyRetry`): the person does not see an error, only the
 *   "waiting" state — and the text about the rest must say exactly that, not "see the error".
 */
export type PartResult = 'saved' | 'refused' | 'waiting';

/** Summary of saving in parts. */
export interface PartsOutcome {
  /** Cells in the batch. */
  readonly total: number;
  /** Cells the server ACCEPTED (sum of successful parts). */
  readonly saved: number;
  /**
   * Cells that did NOT go because the person has already changed or cancelled them while the previous parts were running: their new value
   * will be carried by regular autosave as soon as the rows free up.
   */
  readonly superseded: number;
  /** Parts in the batch. */
  readonly parts: number;
  /** Number (from zero) of the part where we stopped; `null` — all passed. */
  readonly failedPart: number | null;
  /** Why we stopped; `null` — did not stop. `left` — the document was closed in the middle of the batch. */
  readonly stoppedBy: 'refused' | 'waiting' | 'left' | null;
}

interface SaveInPartsOptions {
  /** The slice — for reconciling unsent parts with the store and for one toast per slice. */
  readonly tableInstanceId: number;
  readonly periodKey: number;
  /**
   * The slice cache at the moment of sending a PART: the previous part's response has already raised the row versions in it
   * (`applyPatchLocally`), and the next takes them from there (`B-09`, `withKnownVersions`).
   */
  readonly slice: () => TableSliceDto | undefined;
  /** Versions the person chose explicitly ("Keep mine") — as in the saver. */
  readonly versionOverrides?: ReadonlyMap<string, string> | undefined;
  /** Part ceiling (tests); by default — `PatchCellsMaxCells`. */
  readonly max?: number;
}

/** How many batches in parts are currently running (for `flushAutosaveAndSettle`: exit waits while a batch is running). */
let running = 0;

/** Whether at least one batch in parts is currently running. */
export function isSavingInParts(): boolean {
  return running > 0;
}

/**
 * Sends a batch in parts SEQUENTIALLY: the next one only after the previous one's response.
 *
 * ⛔ Not in parallel: each part is a separate write transaction on the server (up to ~6 s per 50 000 cells), and a bunch
 * of simultaneous such transactions is exactly the price the server ceiling protects against.
 *
 * ⛔ The next part is reconciled with the STORE before sending (review L10, M2): only a cell that is still
 * unsaved with the SAME value goes. One cancelled (Ctrl+Z) or overridden by new input while the previous
 * parts were running does not go: otherwise the server would for a moment receive an already cancelled value (an extra audit record and recalculation),
 * and the new value would go right after anyway. The new value is carried by regular autosave as soon as the rows free up.
 *
 * ⛔ The first failure STOPS sending. What was accepted earlier stays accepted (a part is a separate atomic request;
 * rolling it back would mean one more write on top, and it could fail the same way), and the rest is NOT lost: all edits
 * of the batch already lie in the store (`pendingStore`), a part's success removes from the store only its edits
 * (`discardPendingRows` in `send`), so the unsent remainder stays on screen as unsaved, with the same path
 * of delivery as any failure (`V-01`: "Retry save", conflict dialog, autosave). How much was
 * saved and how much not is told to the person directly (`reportParts`), and this count goes out as soon as the rest is delivered.
 *
 * ⛔ The document was closed in the middle of the batch (the store was reset — the person chose "leave" with unsaved changes in the exit dialog) —
 * the rest does NOT go: without the store there is neither a confirmation mark nor a manual-value reason, so the next part
 * would go as a different request than the one the person saw. It is stated directly how much was saved.
 *
 * ⚠ Undo history does not diverge from the screen because of this: the paste step is one for the whole batch, and the screen shows ALL
 * pasted values — saved and unsaved. Ctrl+Z reverts both groups (the saved one — with a new write,
 * the unsaved one — by replacement in the store), i.e. exactly what the person sees.
 *
 * @param send Sends ONE part and returns what happened to it (it shows a failure itself — grid banner or toast).
 */
export async function saveInParts(
  edits: readonly PendingEdit[],
  send: (part: PendingEdit[]) => Promise<PartResult>,
  options: SaveInPartsOptions,
): Promise<PartsOutcome> {
  const parts = splitIntoParts(edits, options.max);
  const total = edits.length;
  const id = sliceIdOf(options.tableInstanceId, options.periodKey);

  if (parts.length <= 1) {
    const result = parts.length === 0 ? 'saved' : await send(parts[0] ?? []);
    const saved = result === 'saved' ? total : 0;

    return { total, saved, superseded: 0, parts: parts.length, failedPart: result === 'saved' ? null : 0, stoppedBy: stopOf(result) };
  }

  // A new batch in parts in the same slice — the old "not saved" count is no longer about that.
  clearPartialNotice(id);
  const report = reportParts(total);
  const document = currentDocumentId();
  running += 1;

  try {
    // Rows already sent by previous parts: "Keep mine" for them is stale — the response raised the version.
    const sentRows = new Set<string>();
    let saved = 0;
    let superseded = 0;

    for (const [index, raw] of parts.entries()) {
      let part = raw;

      if (index > 0) {
        if (currentDocumentId() !== document) {
          const outcome = finish(total, saved, superseded, parts.length, index, 'left');
          report.stopped(outcome);
          return outcome;
        }

        const still = stillPending(raw, options.tableInstanceId, options.periodKey);
        superseded += raw.length - still.length;
        part = withKnownVersions(still, options.slice(), withoutRows(options.versionOverrides, sentRows));
        if (part.length === 0) {
          report.progress(saved, total - superseded);
          continue;
        }
      }

      for (const edit of part) sentRows.add(edit.rowKey);

      const result = await send(part);
      if (result !== 'saved') {
        const outcome = finish(total, saved, superseded, parts.length, index, stopOf(result));
        const unsent = parts.slice(index).flat();
        report.stopped(outcome);
        if (saved > 0) showPartialNotice(id, options.tableInstanceId, options.periodKey, outcome, unsent);

        return outcome;
      }

      saved += part.length;
      report.progress(saved, total - superseded);
    }

    const outcome = finish(total, saved, superseded, parts.length, null, null);
    report.finished(outcome);

    return outcome;
  } finally {
    running -= 1;
  }
}

function finish(
  total: number,
  saved: number,
  superseded: number,
  parts: number,
  failedPart: number | null,
  stoppedBy: PartsOutcome['stoppedBy'],
): PartsOutcome {
  return { total, saved, superseded, parts, failedPart, stoppedBy };
}

function stopOf(result: PartResult): PartsOutcome['stoppedBy'] {
  return result === 'saved' ? null : result;
}

/** Edits of the part that still lie in the store with the same value (see M2 in the `saveInParts` comment). */
function stillPending(part: readonly PendingEdit[], tableInstanceId: number, periodKey: number): PendingEdit[] {
  const pending = pendingSlice(tableInstanceId, periodKey);

  return part.filter((edit) => {
    const current = pending.get(cellKey(edit));
    return current !== undefined && wasSent(edit, current);
  });
}

function withoutRows(
  overrides: ReadonlyMap<string, string> | undefined,
  rows: ReadonlySet<string>,
): ReadonlyMap<string, string> | undefined {
  if (overrides === undefined || rows.size === 0) return overrides;

  return new Map([...overrides].filter(([rowKey]) => !rows.has(rowKey)));
}

function sliceIdOf(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/** Progress toast number: two batches in parts (two grids) must not update one toast. */
let reportSequence = 0;

/**
 * Progress text — in a POLITE live region (`role="status"`).
 *
 * ⚠ Mantine 7 sets `role="alert"` on the toast root unconditionally (after `...others` — a prop does not override it). The nested
 * `status` region makes UPDATES of the count polite: the nearest live region determines how the reader announces a change
 * in it — "saved 50 000 of 120 000" does not interrupt the person on every part.
 */
function politely(text: string): ReturnType<typeof createElement> {
  return createElement('span', { role: 'status', 'aria-live': 'polite', 'data-save-parts': '' }, text);
}

/**
 * Visible progress of saving in parts — only for a batch of several parts.
 *
 * ⚠ A toast, not a grid banner: the document also saves in parts on behalf of an unmounted grid (`saveOrphanSlice`), where there is
 * no banner. The failure reason is shown by the saver, as for a single request; here — only the count.
 */
function reportParts(total: number): {
  progress(saved: number, of: number): void;
  stopped(outcome: PartsOutcome): void;
  finished(outcome: PartsOutcome): void;
} {
  reportSequence += 1;
  const id = `ecr-patch-parts-${String(reportSequence)}`;
  const progressText = (saved: number, of: number): ReturnType<typeof createElement> =>
    politely(t('grid.saveParts.progress', { saved: formatNumber(saved), total: formatNumber(of) }));

  notifications.show({ id, loading: true, autoClose: false, withCloseButton: false, message: progressText(0, total) });

  return {
    progress(saved, of) {
      notifications.update({ id, loading: true, autoClose: false, withCloseButton: false, message: progressText(saved, of) });
    },
    stopped(outcome) {
      // The progress count always goes out: what was saved and what not is then told by the separate slice toast (or the saver, if nothing
      // was saved — a "0 of N" count would add nothing to the reason).
      notifications.hide(id);

      if (outcome.stoppedBy === 'left') {
        notifications.show({
          color: 'statusWarning',
          autoClose: false,
          closeButtonProps: notificationCloseButtonProps,
          message: t('grid.saveParts.stopped', {
            saved: formatNumber(outcome.saved),
            total: formatNumber(outcome.total - outcome.superseded),
            rest: formatNumber(outcome.total - outcome.superseded - outcome.saved),
          }),
        });
      }
    },
    finished(outcome) {
      notifications.update({
        id,
        loading: false,
        color: 'statusSuccess',
        autoClose: 4000,
        withCloseButton: true,
        closeButtonProps: notificationCloseButtonProps,
        message: politely(t('grid.saveParts.done', { total: formatNumber(outcome.saved), parts: formatNumber(outcome.parts) })),
      });
    },
  };
}

/**
 * Toast "saved X of Y, the rest not" — ONE per slice (review L10, M1).
 *
 * ⛔ Until then it hung without auto-close with a new id each time: Retry or autosave delivered the rest, while the toast still
 * said "not saved", and the next partial failure added a second one next to it with different numbers. Now the toast lives
 * while the store still holds at least one cell of the unsent remainder (with the same value), the count is updated on
 * every store change, and the toast goes out as soon as no remainder is left (delivered, cancelled or discarded by the person).
 */
const partialNotices = new Map<string, () => void>();

function partialNoticeId(id: string): string {
  return `ecr-patch-parts-partial-${id}`;
}

function clearPartialNotice(id: string): void {
  const stop = partialNotices.get(id);
  if (stop === undefined) return;

  partialNotices.delete(id);
  stop();
}

function showPartialNotice(
  id: string,
  tableInstanceId: number,
  periodKey: number,
  outcome: PartsOutcome,
  unsent: readonly PendingEdit[],
): void {
  clearPartialNotice(id);

  const noticeId = partialNoticeId(id);
  const total = outcome.total - outcome.superseded;
  const waiting = outcome.stoppedBy === 'waiting';
  const message = (rest: number, first: boolean): string => {
    const params = {
      saved: formatNumber(total - rest),
      total: formatNumber(total),
      rest: formatNumber(rest),
    };
    if (!first) return t('grid.saveParts.stillUnsaved', params);

    return waiting ? t('grid.saveParts.waiting', params) : t('grid.saveParts.partial', params);
  };

  let rest = stillPending(unsent, tableInstanceId, periodKey).length;
  if (rest === 0) return;

  notifications.show({
    id: noticeId,
    ...(waiting ? {} : { color: 'statusWarning' }),
    autoClose: false,
    closeButtonProps: notificationCloseButtonProps,
    message: message(rest, true),
  });

  const unsubscribe = subscribePending(() => {
    const now = stillPending(unsent, tableInstanceId, periodKey).length;
    if (now === rest) return;

    rest = now;
    if (rest === 0) {
      clearPartialNotice(id);
      return;
    }

    notifications.update({
      id: noticeId,
      ...(waiting ? {} : { color: 'statusWarning' }),
      autoClose: false,
      closeButtonProps: notificationCloseButtonProps,
      message: message(rest, false),
    });
  });

  partialNotices.set(id, () => {
    unsubscribe();
    notifications.hide(noticeId);
  });
}
