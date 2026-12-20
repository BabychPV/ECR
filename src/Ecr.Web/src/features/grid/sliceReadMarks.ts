/**
 * ✎ integ-fx-grid-requests AC-2: one edit = one re-read of the document slices, not two.
 *
 * Slices for a period are re-read by two independent signals: the end of the edit's formula job (`settleRecalculation`, `useCellPatch.ts`) and
 * the end of the methodology run in `calc-status` (`useDocumentIssues`). When the methodology run has ALREADY finished by the time
 * the formula job reached `settle` (or vice versa — `settle` sees the run end before the hook), the second request reads the same thing.
 * Here — a memory of WHO and WHEN has already re-read, so that the second one skips the request.
 *
 * ⚠ Skipped only when the methodology run STARTED after the edit job was registered (it sees its formulas) — a run that
 * was already going before the edit does not account for it, and the re-read after it stays.
 */
interface Marks {
  /** The last re-read from `settle`, made when there was no methodology run ahead. */
  settleReadAt: number | null;
  /** The moment when the hook first saw the run's jobs in `calc-status` (current or last run). */
  runStartedAt: number | null;
  /** The moment of the re-read from the end of the methodology run. */
  runEndReadAt: number | null;
}

const marks = new Map<string, Marks>();
const MarksLimit = 256;

const keyOf = (documentId: number, periodKey: number): string => `${String(documentId)}:${String(periodKey)}`;

function marksOf(documentId: number, periodKey: number): Marks {
  const key = keyOf(documentId, periodKey);
  const known = marks.get(key);
  if (known !== undefined) return known;
  const created: Marks = { settleReadAt: null, runStartedAt: null, runEndReadAt: null };
  marks.set(key, created);
  while (marks.size > MarksLimit) {
    const oldest = marks.keys().next();
    if (oldest.done === true) break;
    marks.delete(oldest.value);
  }

  return created;
}

/** The hook saw the start of the document's methodology run. */
export function noteRunStarted(documentId: number, periodKey: number, now: number = Date.now()): void {
  const state = marksOf(documentId, periodKey);
  state.runStartedAt = now;
  state.runEndReadAt = null;
  state.settleReadAt = null;
}

/** `settle` re-read the slices; `runAhead` — a methodology run is still ahead (then this is an intermediate read, not the final one). */
export function noteSettleRead(documentId: number, periodKey: number, runAhead: boolean, now: number = Date.now()): void {
  if (!runAhead) marksOf(documentId, periodKey).settleReadAt = now;
}

/** The run end has already re-read the slices after the edit job was registered (`jobRegisteredAt`) — `settle` does not read a second time. */
export function runEndAlreadyRead(documentId: number, periodKey: number, jobRegisteredAt: number | null): boolean {
  const state = marks.get(keyOf(documentId, periodKey));

  return (
    state !== undefined &&
    jobRegisteredAt !== null &&
    state.runEndReadAt !== null &&
    state.runStartedAt !== null &&
    state.runStartedAt >= jobRegisteredAt
  );
}

/** `settle` has already re-read the slices AFTER the start of this run (when nothing was ahead of it) — the run end does not read again. */
export function settleAlreadyRead(documentId: number, periodKey: number): boolean {
  const state = marks.get(keyOf(documentId, periodKey));

  return state !== undefined && state.runStartedAt !== null && state.settleReadAt !== null && state.settleReadAt >= state.runStartedAt;
}

/** The hook re-read the slices at the run end. */
export function noteRunEndRead(documentId: number, periodKey: number, now: number = Date.now()): void {
  marksOf(documentId, periodKey).runEndReadAt = now;
}

/** Test: forget everything. */
export function resetSliceReadMarks(): void {
  marks.clear();
}
