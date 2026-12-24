import type { QueryClient } from '@tanstack/react-query';
import { isEventOfSheet, workflowHistoryQuery } from '@/features/workflow/api';
import { refreshSheetWorkflow } from '@/features/workflow/refreshSheetWorkflow';
import { whileStatusStale } from '@/features/workflow/statusStale';
import type { StatusNotice } from './SheetLiveBanners';
import type { StatusChange } from './useSheetChanges';

export interface TransitionSheet {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetDefId: number;
  readonly sheetCode: string | null;
  readonly sheetCopyId: number | null;
}

/**
 * Re-reads what depends on the state of the sheet (`refreshSheetWorkflow` - the same keys as own workflow actions) while the action bar is held
 * disabled (`whileStatusStale`); gives the notice to show, `null` - nothing to say.
 *
 * @param wanted The state on the screen really moved, and no newer transition has come meanwhile.
 */
export async function readTransition(client: QueryClient, sheet: TransitionSheet, transition: StatusChange, wanted: () => boolean): Promise<StatusNotice | null> {
  const { documentId, periodKey, sheetDefId, sheetCode, sheetCopyId } = sheet;
  await whileStatusStale(documentId, periodKey, () => refreshSheetWorkflow(client, documentId, { sheetDefId, periodKey }));
  if (!wanted()) return null;

  let by: string | null = null;
  try {
    const events = await client.fetchQuery({ ...workflowHistoryQuery(documentId, periodKey, sheetCopyId), staleTime: 5_000 });
    const latest = Array.isArray(events) && sheetCode !== null
      ? events.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId) && event.toState === transition.state)
      : undefined;
    by = latest?.byDisplayName ?? null;
  } catch {
    // The author is an accessory: without the log the notice says "another user".
  }

  return wanted() ? { state: transition.state, by } : null;
}
