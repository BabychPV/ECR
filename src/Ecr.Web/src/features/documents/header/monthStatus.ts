/**
 * ✎ doc-header-redesign (макет v5, людина 09.12: «колір має означати статус; підписи мають бути зрозумілими»): ОДНА палітра
 * станів місяця для чипа, смужки 12 місяців і легенди шапки документа. Кольори — ті самі токени, що й у клітинках місяців
 * переліку документів (`documentsList.css`, `.ecr-year-strip-box[data-cell]`): чернетка — сіра, подано — акцент, повернуто —
 * попередження, затверджено — успіх. Сірий — ЛИШЕ чернетка.
 *
 * ✎ doc-head-a2 (макет A″): рядок «Next step» і напис «Not submitted yet» прибрано — роль і термін каже `headModel.ts`.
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
