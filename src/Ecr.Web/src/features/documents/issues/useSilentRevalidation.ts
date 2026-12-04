import { useEffect, useRef } from 'react';
import { clearSavedCells, savedCellsOf, useSavedCells } from './savedEdits';

/**
 * ✎ D-584: пауза після останнього збереження, перш ніж тихо перевірити документ ще раз.
 *
 * ⚠ Ціна перевірки — весь документ (бюджет 3 с p95, `ValidateDocumentHandler`), обмеження 100/хв на людину. Пауза 4 с
 * і не більше однієї перевірки одночасно дають ≤ 15 на хвилину безперервного введення — і жодної, поки людина друкує.
 */
export const RevalidateDelayMs = 4_000;

/** Місяці збережених комірок документа (до номера збереження `upTo`), без повторів, за зростанням. */
export function savedMonths(documentId: number, upTo: number): number[] {
  const months = savedCellsOf(documentId).cells.filter((cell) => cell.seq <= upTo).map((cell) => cell.periodKey);

  return [...new Set(months)].sort((a, b) => a - b);
}

/**
 * ✎ D-584 (людина 28.11: «виправив → пункт зник, без ручного Validate»): після збереження комірок — тиха перевірка
 * документа (без тосту й без відкриття Issues). Поки вона не прийшла, зауваження правлених комірок позначені
 * «перевіряється знову» (`savedEdits`); результат (чи відмова) знімає позначки до збереження, з яким її запустили.
 *
 * `run(months)` — перевірка сторінки (той самий запит, що «Validate», і той самий показ результату) МІСЯЦІВ збережених
 * комірок; `null` — вимкнено.
 */
export function useSilentRevalidation(documentId: number, run: ((months: readonly number[]) => Promise<void>) | null): void {
  const saved = useSavedCells(documentId);
  const runRef = useRef(run);
  runRef.current = run;
  const busy = useRef(false);
  const again = useRef(false);

  useEffect(() => {
    if (saved.cells.length === 0 || runRef.current === null) return undefined;

    const start = async (): Promise<void> => {
      const current = runRef.current;
      if (current === null) return;
      if (busy.current) {
        again.current = true;
        return;
      }
      busy.current = true;
      const upTo = savedCellsOf(documentId).seq;
      try {
        await current(savedMonths(documentId, upTo));
      } catch {
        // ⚠ Тиха перевірка не сповіщає: відмова лише знімає позначки (показано попередній результат), а ручна
        // «Validate» покаже причину, якщо людина її запустить.
      } finally {
        clearSavedCells(documentId, upTo);
        busy.current = false;
      }
      if (again.current) {
        again.current = false;
        if (savedCellsOf(documentId).cells.length > 0) void start();
      }
    };

    const timer = window.setTimeout(() => void start(), RevalidateDelayMs);
    return () => window.clearTimeout(timer);
  }, [documentId, saved.seq, saved.cells.length]);
}
