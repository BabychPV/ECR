/**
 * TC02: key of ONE chat of a document = the table code of the original, `CODE#sheetCopyId` for a copy of the sheet
 * (the same shape the server puts into `TableDiscussionSummaryItemDto.key`, and `sheetStates` of `GET …/tables`).
 *
 * ⛔ A copy and its original share `tableCode`, so every place that finds "the chat of a table" (badge counters, the
 * explicit table choice, query keys) matches by THIS key, never by `tableCode` alone.
 *
 * ⚠ Tiny and import-free: the badge (grid chunk) imports it.
 */
export function chatKey(tableCode: string, sheetCopyId: number | null | undefined, sheetCode?: string | null): string {
  const ref = tableRef(tableCode, sheetCode);

  return sheetCopyId === null || sheetCopyId === undefined ? ref : `${ref}#${String(sheetCopyId)}`;
}

/**
 * ✎ P-1129-ACCESS (portion 6): address of a chat's table — `CODE@SHEET`. The same table code can live on several sheets
 * (`T7_00`), and their discussions are separate; the twin may be hidden from the reader, so the client always names the
 * sheet. `@` never occurs in a code.
 */
export function tableRef(tableCode: string, sheetCode: string | null | undefined): string {
  return sheetCode === null || sheetCode === undefined || sheetCode === '' ? tableCode : `${tableCode}@${sheetCode}`;
}

/** The code of a `tableRef` (path segment of the chat routes). */
export function tableCodeOf(ref: string): string {
  const at = ref.indexOf('@');

  return at < 0 ? ref : ref.slice(0, at);
}

/** The sheet of a `tableRef`; `null` — not named. */
export function sheetCodeOf(ref: string): string | null {
  const at = ref.indexOf('@');

  return at < 0 ? null : ref.slice(at + 1);
}

/** `CODE[@SHEET]#id` → the parts; a plain code (or `#instanceId`, the other `?table=` form) → `copyId: null`. */
export function parseChatKey(key: string): {
  readonly tableCode: string;
  readonly sheetCode: string | null;
  readonly sheetCopyId: number | null;
} {
  const match = /^(.+)#(\d+)$/.exec(key);
  const ref = match?.[1] ?? key;

  return { tableCode: tableCodeOf(ref), sheetCode: sheetCodeOf(ref), sheetCopyId: match === null ? null : Number(match[2]) };
}

/** `sheetCopyId=7` for a copy; empty for the original (the server reads "absent" as the original). Goes AFTER a literal `?`/`&` in the address. */
export function copyParam(sheetCopyId: number | null | undefined): string {
  return sheetCopyId === null || sheetCopyId === undefined ? '' : `sheetCopyId=${String(sheetCopyId)}`;
}

/** Query of one chat: the copy and the sheet of a `tableRef` (portion 6); empty when neither is named. */
export function chatParams(ref: string, sheetCopyId: number | null | undefined): string {
  const sheet = sheetCodeOf(ref);

  return [copyParam(sheetCopyId), sheet === null ? '' : `sheetCode=${encodeURIComponent(sheet)}`].filter((x) => x !== '').join('&');
}
