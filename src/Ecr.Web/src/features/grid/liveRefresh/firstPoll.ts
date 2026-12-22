import { pollSheetChanges } from './api';

/** The first request of a marker chain, sent by the shell before the notices chunk is there. */
export interface FirstPoll {
  readonly key: string;
  readonly answer: ReturnType<typeof pollSheetChanges>;
}

/** One marker chain: document, sheet, period and (✎ RS) sheet copy; `null` - no sheet to watch. */
export function sheetChainKey(documentId: number, sheetDefId: number | null, periodKey: number, sheetCopyId: number | null): string | null {
  return sheetDefId === null
    ? null
    : `${String(documentId)}:${String(sheetDefId)}:${String(periodKey)}${sheetCopyId === null ? '' : `:${String(sheetCopyId)}`}`;
}

/** Takes the marker "since now" of a chain. */
export function startFirstPoll(key: string, documentId: number, sheetDefId: number, periodKey: number, sheetCopyId: number | null): FirstPoll {
  const answer = pollSheetChanges(documentId, sheetDefId, periodKey, null, null, sheetCopyId);
  // The reader (`useSheetChanges`) handles the failure; until it is there this is not an unhandled rejection.
  answer.catch(() => undefined);

  return { key, answer };
}
