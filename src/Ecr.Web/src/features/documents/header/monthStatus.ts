/**
 * ✎ doc-header-redesign (макет v5, людина 09.12: «колір має означати статус; підписи мають бути зрозумілими»): ОДНА палітра
 * станів місяця для чипа, смужки 12 місяців і легенди шапки документа. Кольори — ті самі токени, що й у клітинках місяців
 * переліку документів (`documentsList.css`, `.ecr-year-strip-box[data-cell]`): чернетка — сіра, подано — акцент, повернуто —
 * попередження, затверджено — успіх. Сірий — ЛИШЕ чернетка.
 *
 * Чисті функції (тест `monthStatus.test.ts`): що показати в рядку «Next step» і в блоці дій, коли дії немає, — лише за станом
 * місяця й тим, які дії модель (`useSheetActions`) дала цій людині. Нових дій процесу тут немає.
 */

/** Клітинка палітри (атрибут `data-cell` чипа, смужки й легенди). */
export type MonthCell = 'draft' | 'submitted' | 'returned' | 'approved' | 'unknown';

/** Порядок легенди. */
export const LegendStates = ['Draft', 'Submitted', 'Rejected', 'Approved'] as const;

/** Стан аркуша за місяць (код сервера) → клітинка палітри; невідомий стан — `unknown` (без кольору стану). */
export function monthCellOf(status: string | null | undefined): MonthCell {
  switch (status) {
    case 'Draft':
      return 'draft';
    case 'Submitted':
      return 'submitted';
    case 'Rejected':
      return 'returned';
    case 'Approved':
      return 'approved';
    default:
      return 'unknown';
  }
}

/** Які дії процесу модель дала цій людині над місяцем шапки (після вибору місяця). */
export interface HeadActions {
  readonly submit: boolean;
  /** Approve або «Return for edits» (Reject) поданого місяця. */
  readonly decide: boolean;
  /** «Reopen for edits» затвердженого (у звичайному документі — і поданого) місяця. */
  readonly reopen: boolean;
}

/** Речення рядка «Next step» (текст — літеральним ключем у `NextStepLine`, сторож каталогу бачить кожен). */
export type NextText =
  | 'noApproval'
  | 'decide'
  | 'submit'
  | 'resubmit'
  | 'waitApprover'
  | 'approved'
  | 'approvedReopen'
  | 'waitOwnerReturned'
  | 'waitOwnerDraft'
  | 'unknown';

/** Рядок «Next step»: вид (заголовок «Your decision» / «Next step» / «Nothing to do») і одне речення. */
export interface NextStep {
  readonly kind: 'decision' | 'next' | 'none';
  readonly text: NextText;
}

const step = (kind: NextStep['kind'], text: NextText): NextStep => ({ kind, text });

/**
 * Рядок «Next step» за станом місяця й діями цієї людини.
 *
 * - є рішення (подано, людина погоджує) — «Your decision»;
 * - можна подати (чернетка / повернуто) — «Next step»;
 * - інакше — «Nothing to do» з поясненням, чого чекаємо (від кого), або що робити, якщо цифри мають змінитися.
 */
export function nextStepOf(status: string | null, actions: HeadActions, workflowOff = false): NextStep {
  if (workflowOff) return step('none', 'noApproval');
  if (actions.decide) return step('decision', 'decide');
  if (actions.submit) return step('next', status === 'Rejected' ? 'resubmit' : 'submit');

  switch (status) {
    case 'Submitted':
      return step('none', 'waitApprover');
    case 'Approved':
      return step('none', actions.reopen ? 'approvedReopen' : 'approved');
    case 'Rejected':
      return step('none', 'waitOwnerReturned');
    case 'Draft':
      return step('none', 'waitOwnerDraft');
    default:
      return step('none', 'unknown');
  }
}

/**
 * Напис у блоці дій, коли дії процесу над місяцем у цієї людини немає (макет v5: «Not submitted yet» / «Waiting for the
 * owner»); `null` — напису немає (є дія, або місяць затверджено, або стан невідомий).
 */
export type IdleNote = 'notSubmitted' | 'waitingOwner' | 'waitingApprover';

export function idleNoteOf(status: string | null, actions: HeadActions, workflowOff = false): IdleNote | null {
  if (workflowOff || actions.submit || actions.decide || actions.reopen) return null;

  switch (status) {
    case 'Draft':
      return 'notSubmitted';
    case 'Rejected':
      return 'waitingOwner';
    case 'Submitted':
      return 'waitingApprover';
    default:
      return null;
  }
}
