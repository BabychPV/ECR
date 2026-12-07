/**
 * ✎ integ-fx-grid-requests AC-2: одна правка = одне перечитування зрізів документа, а не два.
 *
 * Зрізи за період перечитують два незалежні сигнали: кінець задачі формул правки (`settleRecalculation`, `useCellPatch.ts`) і
 * кінець прогону методологій у `calc-status` (`useDocumentIssues`). Коли прогін методологій ВЖЕ закінчився на момент, коли
 * задача формул доїхала до `settle` (чи навпаки — `settle` бачить кінець прогону раніше за хук), другий запит читає те саме.
 * Тут — пам'ять про те, ХТО і КОЛИ вже перечитав, щоб другий пропустив запит.
 *
 * ⚠ Пропуск лише тоді, коли прогін методологій СТАРТУВАВ після постановки задачі правки (він бачить її формули) — прогін, що
 * йшов уже до правки, її не враховує, і перечитування після нього лишається.
 */
interface Marks {
  /** Останнє перечитування з `settle`, зроблене, коли прогону методологій попереду вже не було. */
  settleReadAt: number | null;
  /** Момент, коли хук вперше побачив задачі прогону в `calc-status` (поточний або останній прогін). */
  runStartedAt: number | null;
  /** Момент перечитування з кінця прогону методологій. */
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

/** Хук побачив початок прогону методологій документа. */
export function noteRunStarted(documentId: number, periodKey: number, now: number = Date.now()): void {
  const state = marksOf(documentId, periodKey);
  state.runStartedAt = now;
  state.runEndReadAt = null;
  state.settleReadAt = null;
}

/** `settle` перечитав зрізи; `runAhead` — прогон методологій ще попереду (тоді це проміжне читання, а не підсумок). */
export function noteSettleRead(documentId: number, periodKey: number, runAhead: boolean, now: number = Date.now()): void {
  if (!runAhead) marksOf(documentId, periodKey).settleReadAt = now;
}

/** Кінець прогону вже перечитав зрізи після постановки задачі правки (`jobRegisteredAt`) — `settle` другий раз не читає. */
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

/** `settle` уже перечитав зрізи ПІСЛЯ початку цього прогону (коли попереду нього нічого не було) — кінець прогону не читає вдруге. */
export function settleAlreadyRead(documentId: number, periodKey: number): boolean {
  const state = marks.get(keyOf(documentId, periodKey));

  return state !== undefined && state.runStartedAt !== null && state.settleReadAt !== null && state.settleReadAt >= state.runStartedAt;
}

/** Хук перечитав зрізи по кінцю прогону. */
export function noteRunEndRead(documentId: number, periodKey: number, now: number = Date.now()): void {
  marksOf(documentId, periodKey).runEndReadAt = now;
}

/** Тест: забути все. */
export function resetSliceReadMarks(): void {
  marks.clear();
}
