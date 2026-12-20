import type { CreateRowLocksRequest, RowLockDto } from '@/features/documents/rowLocks/api';
import { parseDateOnly } from '@/shared/format/dateOnly';
import { t } from '@/shared/i18n';
import type { LockTable } from './rowLockModel';

/*
 * ✎ rowlock-split (PSS-20 budget): the «Lock rows…» dialog form — a separate module imported ONLY by the lazy
 * `RowLockDialog`. A module shared by the grid and the dialog is put by Rollup into the grid chunk (already loaded when the dialog
 * opens), and then the dialog closure is the whole `SheetWorkspace`. ⛔ Do not import from here in the grid.
 */

/** Dialog form state. */
export interface LockForm {
  readonly rowKeys: readonly string[];
  readonly fromDate: string;
  readonly toDate: string;
  readonly note: string;
}

/** Longest note (`doc.RowLock.Note nvarchar(400)`); the server rejects a longer one anyway (`lockNoteTooLong`). */
export const MaxNoteLength = 400;

/**
 * Key of the first form error text; `null` — the form can be submitted.
 *
 * ⚠ Only what is visible without the server: empty strings or dates and an end earlier than the start. «In the past» and «longer than
 * 10 years» are computed by the server in the PROJECT time zone (`lockRangeInvalid`) — the client does not know it and does not guess.
 */
export function lockFormError(form: LockForm): LockFormError | null {
  if (form.rowKeys.length === 0) return 'noRows';
  if (parseDateOnly(form.fromDate) === null || parseDateOnly(form.toDate) === null) return 'dates';
  // `yyyy-MM-dd` is compared as a string the same way as a date.
  if (form.toDate < form.fromDate) return 'range';
  if (form.note.length > MaxNoteLength) return 'note';

  return null;
}

/** What is wrong with the form (the first error). */
export type LockFormError = 'noRows' | 'dates' | 'range' | 'note';

/**
 * Form error text. ⚠ Keys are literals in each branch, not `t(variable)`: the catalog key guard counts places with a
 * dynamic key, and a literal lets it check that the text is in the seed.
 */
export function lockFormErrorText(error: LockFormError): string {
  switch (error) {
    case 'noRows':
      return t('rowLock.errorNoRows');
    case 'dates':
      return t('rowLock.errorDates');
    case 'range':
      return t('rowLock.errorRange');
    case 'note':
      return t('rowLock.errorNote', { max: MaxNoteLength });
  }
}

/** Body of `POST …/row-locks` from the form (an empty note — `null`). */
export function lockRequest(form: LockForm, table: LockTable, periodKey: number): CreateRowLocksRequest {
  const note = form.note.trim();

  return {
    periodKey,
    sheetCode: table.sheetCode,
    tableCode: table.tableCode,
    sheetCopyId: table.sheetCopyId,
    rowKeys: [...form.rowKeys],
    fromDate: form.fromDate,
    toDate: form.toDate,
    note: note.length === 0 ? null : note,
  };
}

/**
 * ✎ fx-live-b87-meds AC-3: the line about a current lock in the dialog. ⛔ Its own, not `lockHint` from `rowLockModel`: that module (date format,
 * grid data) is shared with the grid, and importing it into the dialog brought grid modules back into the dialog chunk (PSS-20 budget). The date is `yyyy-MM-dd`,
 * as in the dialog fields.
 */
export function existingLockText(lock: RowLockDto): string {
  const owner = lock.ownerDisplayName !== null && lock.ownerDisplayName.trim().length > 0 ? lock.ownerDisplayName : t('rowLock.ownerUnknown');

  return t('rowLock.badgeHint', { owner, until: lock.lockUntil });
}
