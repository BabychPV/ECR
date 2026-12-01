/**
 * ✎ integ-issues-freshness AC-2 (людина 29.11: «Nothing to fix», а біля таблиці жовте «1»): ОДНЕ правило «цю проблему
 * розрахунку показуємо людині» — для бейджа таблиці в навігаторі (`SheetWorkspace` → `TableNavigator`) і для переліку
 * Issues (`buildDocumentIssues`). Доти бейдж рахував усі записи `calculation-issues`, а Issues відкидав `RowInactive`
 * (рядок, відсіяний фільтром активності D-425, — довідка, не проблема), і числа розходились на тих самих даних.
 *
 * ⚠ Пакет C (`integ-row-active-condition`) змінить правило («рядок виключено УСІМА методологіями») — саме тут і лише тут:
 * сторож `personFacing.guard.test.ts` тримає, що обидва споживачі йдуть через цю функцію.
 *
 * ⚠ Модуль без залежностей: його бере і чанк сітки (навігатор), і лінивий інспектор (`D-132`).
 */

/** Вид проблеми рядка, відсіяного фільтром активності (`unmatchedRowsModel.RowInactiveKind`). */
export const RowInactiveIssueKind = 'RowInactive';

/** Що треба знати про проблему, щоб вирішити, чи показувати її людині. */
export interface PersonFacingCandidate {
  readonly kind: string;
}

/** Чи показувати проблему розрахунку людині (лічильники, бейджі, перелік Issues). */
export function isPersonFacingIssue(issue: PersonFacingCandidate): boolean {
  return issue.kind !== RowInactiveIssueKind;
}
