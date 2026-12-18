import type { CreateRowLocksRequest, RowLockDto } from '@/features/documents/rowLocks/api';
import { parseDateOnly } from '@/shared/format/dateOnly';
import { t } from '@/shared/i18n';
import type { LockTable } from './rowLockModel';

/*
 * ✎ rowlock-split (бюджет PSS-20): форма діалогу «Заблокувати рядки…» — окремим модулем, який імпортує ЛИШЕ лінивий
 * `RowLockDialog`. Модуль, спільний для сітки й діалогу, Rollup кладе в чанк сітки (він уже завантажений, коли діалог
 * відкривається), і тоді замикання діалогу — весь `SheetWorkspace`. ⛔ Не імпортувати звідси в сітці.
 */

/** Стан форми діалогу. */
export interface LockForm {
  readonly rowKeys: readonly string[];
  readonly fromDate: string;
  readonly toDate: string;
  readonly note: string;
}

/** Найдовша примітка (`doc.RowLock.Note nvarchar(400)`); довшу сервер однаково відхилить (`lockNoteTooLong`). */
export const MaxNoteLength = 400;

/**
 * Ключ тексту першої помилки форми; `null` — форму можна надсилати.
 *
 * ⚠ Лише те, що видно без сервера: порожні рядки чи дати й кінець раніше за початок. «У минулому» і «довше
 * 10 років» рахує сервер у часовому поясі ПРОЄКТУ (`lockRangeInvalid`) — клієнт його не знає і не вгадує.
 */
export function lockFormError(form: LockForm): LockFormError | null {
  if (form.rowKeys.length === 0) return 'noRows';
  if (parseDateOnly(form.fromDate) === null || parseDateOnly(form.toDate) === null) return 'dates';
  // `yyyy-MM-dd` порівнюється рядком так само, як датою.
  if (form.toDate < form.fromDate) return 'range';
  if (form.note.length > MaxNoteLength) return 'note';

  return null;
}

/** Що не так із формою (перша помилка). */
export type LockFormError = 'noRows' | 'dates' | 'range' | 'note';

/**
 * Текст помилки форми. ⚠ Ключі — літералами в кожній гілці, а не `t(змінна)`: сторож ключів каталогу рахує місця з
 * динамічним ключем, і літерал дає перевірити, що текст є в сіді.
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

/** Тіло `POST …/row-locks` із форми (порожня примітка — `null`). */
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
 * ✎ fx-live-b87-meds AC-3: рядок про чинне блокування в діалозі. ⛔ Свій, а не `lockHint` з `rowLockModel`: той модуль (формат дати,
 * дані сітки) спільний із сіткою, і його імпорт у діалог повертав у чанк діалогу модулі сітки (бюджет PSS-20). Дата — `yyyy-MM-dd`,
 * як і в полях діалогу.
 */
export function existingLockText(lock: RowLockDto): string {
  const owner = lock.ownerDisplayName !== null && lock.ownerDisplayName.trim().length > 0 ? lock.ownerDisplayName : t('rowLock.ownerUnknown');

  return t('rowLock.badgeHint', { owner, until: lock.lockUntil });
}
