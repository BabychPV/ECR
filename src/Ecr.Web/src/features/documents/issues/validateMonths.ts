/*
 * ⚠ Окремим модулем без React (`D-132`): `DocumentPage` потребує лише цієї функції, а статичний імпорт хука тягнув би в чанк
 * маршруту й сховище збережень.
 */

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): тиха перевірка — ТИХ місяців, у яких збережено комірки.
 *
 * ⛔ Річний вигляд: сервер пише результат перевірки по МІСЯЦЯХ, а сторінка раніше перевіряла лише період екрана (якір),
 * тож виправлена знахідка грудня лишалась у збереженому результаті грудня, і її читання знову показувало.
 * Тут — по одному запиту на місяць (≤ 12), послідовно: перевірка важка (бюджет 3 с p95), а паралельні прогони одного
 * документа не пришвидшують, а лише впираються в ліміт 100/хв.
 *
 * Помилка одного місяця не зупиняє решту (їх теж треба перевірити); перша помилка кидається після всіх.
 */
export async function validateMonths(months: readonly number[], validateOne: (month: number) => Promise<void>): Promise<void> {
  const unique = [...new Set(months)].sort((a, b) => a - b);
  let failed = false;
  let failure: unknown = null;
  for (const month of unique) {
    try {
      await validateOne(month);
    } catch (error) {
      if (!failed) {
        failed = true;
        failure = error;
      }
    }
  }
  if (failed) throw failure as Error;
}
