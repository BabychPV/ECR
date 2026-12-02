/**
 * ✎ integ-required-inputs-submit-gap AC-3 (людина 02.12: «якщо в мене не працювало обладнення в цьому місяці — тоді я
 * подав і попереджень не має бути, але якщо я повертаюся у чернетку — так, вони мають повернутися»).
 *
 * Місяць, заблокований робочим процесом (аркуш за період ПОДАНО чи ЗАТВЕРДЖЕНО), «Missing input» не показує й не
 * рахує — ні Issues, ні бейдж таблиці. Збережені проблеми не видаляються: повернення місяця в чернетку повертає їх.
 * Ключі — «таблиця × період» і «таблиця × номер місяця» (рядок «року» несе `monthNumber`, а не період).
 */
export const lockedMonthKey = (tableDefId: number, periodKey: number): string => `${String(tableDefId)}|${String(periodKey)}`;

export const lockedMonthNumberKey = (tableDefId: number, monthNumber: number): string => `${String(tableDefId)}|m${String(monthNumber)}`;

/** Проблема «бракує входів» місяця, який заблоковано робочим процесом. */
export function isLockedMissingInput(
  issue: { readonly kind: string; readonly monthNumber?: number | null },
  tableDefId: number | undefined,
  periodKey: number | null,
  locked: ReadonlySet<string>,
): boolean {
  if (issue.kind !== 'MissingInputs' || tableDefId === undefined || locked.size === 0) return false;
  if (periodKey !== null && locked.has(lockedMonthKey(tableDefId, periodKey))) return true;

  return issue.monthNumber != null && locked.has(lockedMonthNumberKey(tableDefId, issue.monthNumber));
}
