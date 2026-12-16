import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { invalidateSlices } from '@/features/grid/sliceCache';

/** Sheet × period whose approval state changed. */
export interface SheetAddress {
  readonly sheetDefId: number;
  readonly periodKey: number;
}

/**
 * Re-reads everything that depends on the approval state of a sheet × period — ONE list for both callers:
 * own workflow actions (`useSheetActions`) and a transition by someone else seen by the live poll (LIVE-STATUS).
 *
 * - `['document', id, period]` — summary (sheet states → banner, lock, buttons), workflow history, recall and
 *   approver-edit availability (all under this prefix);
 * - ⛔ AN-28/L8-02: slices of THIS sheet — `cellPermissions` depend on the state (`EditRules.CanEdit` →
 *   `DocumentSubmitted`); other sheets' slices are only marked stale;
 * - ✎ D-441: submission target and month-column statuses depend on the states of the sheet in ALL periods;
 * - ✎ D-449: "Awaiting approval" / "Returned" in My tasks — not awaited (not this page).
 */
export async function refreshSheetWorkflow(client: QueryClient, documentId: number, at: SheetAddress): Promise<void> {
  // speed-first-open (AC-1): `calculation-issues(-year)` лежать під тим самим префіксом, але від стану подання не залежать
  // і найважчі (рік ≈ 4 с на сервері): `await` на них тримав розв'язання мутації (кнопка, тост «Submitted») ~7 с, а зріз
  // чекав у черзі за ними. Їх так само інвалідують (перечитаються), але розв'язання мутації їх не чекає.
  const summary = queryKeys.document.summary(documentId, at.periodKey);
  const issues = (heavy: boolean) => ({
    queryKey: summary,
    predicate: (query: { queryKey: readonly unknown[] }) => String(query.queryKey[3]).startsWith('calculation-issues') === heavy,
  });
  void client.invalidateQueries(issues(true));
  // Цілі подання ІНШИХ аркушів (стани вкладок) від цієї дії не залежать — перечитуються без очікування.
  void client.invalidateQueries({
    queryKey: ['submission-target', documentId],
    predicate: (query) => query.queryKey[2] !== at.sheetDefId,
  });
  // Три незалежні перечитування — паралельно (раніше — одне за одним: сума трьох черг замість найдовшої).
  await Promise.all([
    client.invalidateQueries(issues(false)),
    invalidateSlices(client, { documentId, periodKey: at.periodKey, sheetDefId: at.sheetDefId }),
    client.invalidateQueries({ queryKey: ['submission-target', documentId, at.sheetDefId] }),
  ]);
  void client.invalidateQueries({ queryKey: ['approval-queue'] });
  void client.invalidateQueries({ queryKey: ['returned-sheets'] });
  // ✎ project-window (етап 6): «Завдання проєктів» (аркуші для архівації) теж міняє подання/погодження.
  void client.invalidateQueries({ queryKey: ['project-tasks'] });
}
