import { useEffect, useRef } from 'react';
import { clearSavedCells, savedCellsOf, useSavedCells, type SavedCell } from './savedEdits';

/**
 * ✎ D-584: pause after the last save before silently re-checking the document.
 *
 * ⚠ The check costs the whole document (budget 3 s p95, `ValidateDocumentHandler`), limit 100/min per person. A 4 s pause
 * and at most one check at a time give ≤ 15 per minute of continuous input — and none while the person is typing.
 */
export const RevalidateDelayMs = 4_000;

/**
 * ✎ D-584 (human 28.11: "fixed → the item disappeared, no manual Validate"): after saving cells — a silent check of the
 * document (without a toast and without opening Issues). Until it arrives, the issues of the edited cells are marked
 * "checking again" (`savedEdits`); the result (or a refusal) clears the marks up to the save it was launched with.
 *
 * `run(cells)` — a page check (the same request as "Validate", and the same result display) for the saved cells
 * it was launched with (✎ P-1204-ISSUES-FINAL: the page names their MONTHS — `monthsOfSaved`); `null` — disabled.
 */
export function useSilentRevalidation(documentId: number, run: ((cells: readonly SavedCell[]) => Promise<void>) | null): void {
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
      const { seq: upTo, cells } = savedCellsOf(documentId);
      try {
        await current(cells.filter((cell) => cell.seq <= upTo));
      } catch {
        // ⚠ The silent check does not notify: a refusal only clears the marks (the previous result stays shown), and a manual
        // "Validate" will show the reason if the person runs it.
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
