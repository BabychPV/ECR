import type { QueryClient } from '@tanstack/react-query';
import { isSliceKey } from '@/api/queryKeys';
import { invalidateAllSlices } from '@/features/grid/allSlices';
import { EditorCloseCheckMs, editorOpenIn } from '@/features/grid/heldWhileEditing';
import { currentDocumentId, markPendingRejected, pendingSlices } from '@/features/grid/pendingStore';
import { t } from '@/shared/i18n';
import { AnswerLimitMs, concernsDocument, within, type MoveOver } from '@/shared/polling/movingReads';

/** What was typed under the former titles is not sent by itself: the same code may mean something else now. The person decides. */
function holdTyped(): void {
  for (const { tableInstanceId, periodKey, edits } of pendingSlices({ sendableOnly: true })) {
    markPendingRejected(tableInstanceId, periodKey, edits.map((edit) => ({ edit, message: t('grid.typedBeforeMove'), scope: 'cell' as const, former: true as const })));
  }
}

/**
 * F380: a project was moved to another version while the page was open. The same as at the end of one's own move
 * (`useMigrationJobCompletion`): everything is read anew, the slices by the hidden-grids rule - they were not refused, so nothing else would
 * tell them that their columns, titles and units are of the former version.
 *
 * ⛔ The slices come first and the refused readings last: the line about the move goes away with these, and the grid above which it stands
 * must not be of the former version by then.
 */
export async function readAfterMove(client: QueryClient, { released, held }: MoveOver): Promise<void> {
  // A number being typed right now belongs to the former title too: it is let into the store first.
  while (editorOpenIn(document)) await new Promise((resolve) => setTimeout(resolve, EditorCloseCheckMs));

  const documentId = currentDocumentId();
  const typedHere = documentId !== null
    && client.getQueryCache().getAll().some((query) => released(query) && concernsDocument(query.state.error, documentId));
  if (typedHere) holdTyped();
  await within<unknown>(AnswerLimitMs, Promise.all([
    invalidateAllSlices(client),
    // A refused slice of a hidden grid has nothing to show: it is read, not only marked.
    client.refetchQueries({ predicate: (query) => isSliceKey(query.queryKey) && released(query) }, { cancelRefetch: false }),
  ]), null);
  if (typedHere) holdTyped();
  await within(AnswerLimitMs, client.invalidateQueries({ predicate: (query) => !isSliceKey(query.queryKey) && !held(query) }), undefined);
}
