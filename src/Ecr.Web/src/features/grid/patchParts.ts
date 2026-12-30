import { createElement } from 'react';
import { notifications } from '@mantine/notifications';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { byVersion, type PendingEdit } from './cellPatchRequest';
import { withKnownVersions } from './knownVersions';
import { cellKey, currentDocumentId, pendingSlice, subscribePending, wasSent } from './pendingStore';
import { PatchCellsMaxCells, saveInParts, stopOf, type PartResult, type PartsOutcome, type SaveInPartsOptions } from './saveInParts';

/*
 * ⛔ PSS-17 (human decision #12, 20.11): a batch of edits larger than the server ceiling is SPLIT into parts instead of being
 * rejected. Until then a paste (fill, Undo of a large paste, accumulated autosave) went as ONE `PATCH`, and
 * the server answered `422 ECR-REQ-0422 patchTooLarge` for the whole batch — with no way at all to save such a batch.
 *
 * ⚠ A separate module, not in `DocumentGrid.tsx`: BOTH slice savers split — the grid (`save`) and the document
 * on behalf of an unmounted grid (`autosave.ts`, `saveOrphanSlice`); if they diverged, "over the ceiling" would be saved only
 * from the screen. Both call `saveInParts.ts`, which loads this module only for a batch above the ceiling (grid chunk budget).
 *
 * ⚠ What is NOT here. Validation of the whole paste happens before the first part, as before, and not in this module: `planPaste` (rights,
 * "the system calculates", ambiguous numbers — the whole buffer or nothing), the manual-value reason dialogs and
 * confirmation (one per batch), `computedEditsOf` in the saver (computed cells — before the split). The batch
 * arrives here already validated; the parts only carry it.
 */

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
 * ⛔ This module is loaded on demand, so the person could cancel a cell or close the document while it was on its way: the FIRST
 * part is reconciled like the others, and `document` is the one open when the save began.
 *
 * @param send Sends ONE part and returns what happened to it (it shows a failure itself — grid banner or toast).
 */
export async function sendParts(
  edits: readonly PendingEdit[],
  send: (part: PendingEdit[]) => Promise<PartResult>,
  options: SaveInPartsOptions,
  document: number | null,
): Promise<PartsOutcome> {
  const parts = splitIntoParts(edits, options.max);
  const total = edits.length;
  const id = sliceIdOf(options.tableInstanceId, options.periodKey);

  // A new batch in parts in the same slice — the old "not saved" count is no longer about that.
  clearPartialNotice(id);
  const report = reportParts(total);

  // Rows already sent by previous parts: "Keep mine" for them is stale — the response raised the version.
  const sentRows = new Set<string>();
  let saved = 0;
  let superseded = 0;

  for (const [index, raw] of parts.entries()) {
    if (currentDocumentId() !== document) {
      const outcome = finish(total, saved, superseded, parts.length, index, 'left');
      report.stopped(outcome);
      return outcome;
    }

    const still = stillPending(raw, options.tableInstanceId, options.periodKey);
    superseded += raw.length - still.length;
    // The saver has just given the first part its versions; the next ones take them from the previous response.
    const part = index === 0 ? still : withKnownVersions(still, options.slice(), withoutRows(options.versionOverrides, sentRows));
    if (part.length === 0) {
      report.progress(saved, total - superseded);
      continue;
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
}

/**
 * F381: a batch of numbers typed under different versions of the template: one save per version, one after the other. Like a part, the next one
 * goes only while the document is still open, and only with the cells that nobody has corrected or cancelled meanwhile.
 */
export async function sendByVersion(
  edits: readonly PendingEdit[],
  send: (part: PendingEdit[]) => Promise<PartResult>,
  options: SaveInPartsOptions,
  document: number | null,
): Promise<PartsOutcome> {
  let outcome = finish(edits.length, 0, 0, 0, null, null);
  const sentRows = new Set<string>();
  for (let left = byVersion(edits); left.first.length > 0; left = byVersion(left.others)) {
    if (currentDocumentId() !== document) return { ...outcome, failedPart: outcome.failedPart ?? outcome.parts, stoppedBy: outcome.stoppedBy ?? 'left' };
    const still = stillPending(left.first, options.tableInstanceId, options.periodKey);
    // The versions of the rows are those the save before this one has left.
    const versionOverrides = withoutRows(options.versionOverrides, sentRows);
    const part = sentRows.size === 0 ? still : withKnownVersions(still, options.slice(), versionOverrides);
    for (const edit of part) sentRows.add(edit.rowKey);
    const own = await saveInParts(part, send, { ...options, versionOverrides });
    outcome = {
      total: outcome.total,
      saved: outcome.saved + own.saved,
      superseded: outcome.superseded + own.superseded + left.first.length - still.length,
      parts: outcome.parts + own.parts,
      failedPart: outcome.failedPart ?? (own.failedPart === null ? null : outcome.parts + own.failedPart),
      stoppedBy: outcome.stoppedBy ?? own.stoppedBy,
    };
  }

  return outcome;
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

/** Edits of the part that still lie in the store with the same value (see M2 in the `sendParts` comment). */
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
