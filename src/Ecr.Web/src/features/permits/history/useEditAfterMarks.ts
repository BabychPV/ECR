import { useCallback, useEffect, useRef } from 'react';
import { holdKeysForSplit, LongestMarksWaitMs, releaseKeysForSplit } from './splitRequest';

/** What the grid says when an editor is about to open (`beforeeditstart`). */
export interface EditStart {
  readonly prop?: unknown;
  readonly model?: unknown;
  readonly rowIndex?: number;
  readonly type?: string;
  /** The typed character; empty for Enter, F2 and a double click. */
  readonly val?: unknown;
}

interface EditableGrid extends HTMLElement {
  setCellEdit?: (row: number, prop: string, rowType?: string) => Promise<void>;
  getFocused?: () => Promise<{ readonly model?: unknown; readonly column?: { readonly prop?: unknown } } | null>;
}

/**
 * fx-small-findings AC-1: which editor opens is decided when it is known which cells two permits share. That comes ~0.4 s after the
 * cells: Enter in between opened the ordinary editor, and the number typed there was refused by the server.
 *
 * ⛔ A typed character that opens an editor is never held here: the ordinary editor opens at once and the wait ends. One typed during the
 * wait stays with `keyCommitGate` until the answer (F255).
 *
 * @param unknown it isn't known yet which cells are shared.
 * @param mayBeShared whether the cell can be one at all (a number).
 * @param openSplit opens the split of a shared cell; `false` - the cell isn't shared.
 */
export function useEditAfterMarks(
  unknown: boolean,
  mayBeShared: (prop: unknown) => boolean,
  openSplit: (start: EditStart) => boolean,
  rowKeyOf: (model: unknown) => string,
): (event: CustomEvent<EditStart>) => void {
  const waiting = useRef<{ readonly start: EditStart; readonly grid: EditableGrid; readonly timer: ReturnType<typeof setTimeout> } | null>(null);
  const latest = useRef({ openSplit, rowKeyOf });
  latest.current = { openSplit, rowKeyOf };

  const stopWaiting = useCallback(() => {
    if (waiting.current !== null) {
      clearTimeout(waiting.current.timer);
      releaseKeysForSplit(waiting.current.grid);
    }
    waiting.current = null;
  }, []);

  const decide = useCallback(async () => {
    const one = waiting.current;
    if (one === null) return;
    const { start, grid } = one;
    const focused = await grid.getFocused?.();
    // Another key, another cell or another table since then: that is what the person wants now.
    if (waiting.current !== one) return;
    stopWaiting();
    if (!grid.isConnected || grid.querySelector('.edit-input-wrapper') !== null) return;
    const row = latest.current.rowKeyOf;
    if (focused === null || focused === undefined || row(focused.model) !== row(start.model) || focused.column?.prop !== start.prop) return;
    if (latest.current.openSplit(start) || start.rowIndex === undefined) return;

    await grid.setCellEdit?.(start.rowIndex, String(start.prop), start.type);
  }, [stopWaiting]);

  useEffect(() => {
    if (!unknown) void decide();
  }, [unknown, decide]);
  useEffect(() => stopWaiting, [stopWaiting]);

  return useCallback(
    (event) => {
      stopWaiting();
      const start = event.detail;
      if (latest.current.openSplit(start)) {
        event.preventDefault();

        return;
      }
      if (!unknown || (start.val !== undefined && start.val !== '') || !mayBeShared(start.prop) || !(event.target instanceof HTMLElement)) return;

      event.preventDefault();
      waiting.current = { start, grid: event.target, timer: setTimeout(() => void decide(), LongestMarksWaitMs) };
      holdKeysForSplit(event.target);
    },
    [unknown, mayBeShared, decide, stopWaiting],
  );
}
