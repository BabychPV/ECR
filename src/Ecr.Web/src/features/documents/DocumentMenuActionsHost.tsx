import { useEffect, useLayoutEffect, type JSX } from 'react';
import type { DocumentSummary } from '@/api/types';
import { useBusinessKeyChangeAction } from './BusinessKeyChangeAction';
import { DeleteDocumentPermission, useDeleteDocumentAction } from './DeleteDocumentAction';
import { useDocumentLogActions } from './DocumentLogActions';
import { PurgeDocumentPermission, usePurgeDocumentAction } from './PurgeDocumentAction';
import { useVersionMigrationAction } from './VersionMigrationAction';
import { useEditAssignmentsAction } from '@/features/editAssignments/EditAssignmentsAction';
import { publishDocumentMenuItems } from './documentMenuItems';
import { can, useSession } from '@/shared/session/useSession';

type EditAssignmentsSheets = Parameters<typeof useEditAssignmentsAction>[0]['sheets'];

/** What the "More" menu actions need from the document page. */
export interface DocumentMenuActionsHostProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly yearLayout: boolean;
  readonly document: DocumentSummary | undefined;
  readonly sheets: EditAssignmentsSheets;
  readonly sheetCodes: readonly string[];
}

/**
 * ✎ perf-live-doc96 (route budget D-132, CI "Client budget" 250.1 KB): the document "More" menu actions — "History"/"Compare
 * versions", case number change, move to a new template version, edit access, deleting a draft and a document with
 * data — as a lazy chunk, outside the first paint. The same hooks and the same rights as before on the page: the menu items
 * are published to the action row (`documentMenuItems`), the dialogs, drawer and refusal banners — here, in the place where the page drew them.
 */
export function DocumentMenuActionsHost({
  documentId,
  periodKey,
  yearLayout,
  document,
  sheets,
  sheetCodes,
}: DocumentMenuActionsHostProps): JSX.Element {
  const session = useSession();
  const documentLog = useDocumentLogActions({ documentId, periodKey, year: yearLayout });
  const businessKeyChange = useBusinessKeyChangeAction({ documentId, document, periodKey });
  const versionMigration = useVersionMigrationAction({ documentId, document });
  const editAssignments = useEditAssignmentsAction({ documentId, document, sheets });
  const deletion = useDeleteDocumentAction({
    documentId,
    document,
    sheetCodes,
    // ✎ P-1129-ACCESS (AC-6): the right is the server's decision on the card (the owner deletes their own draft without `Document.Delete`).
    allowed: document?.canDelete ?? can(session.data, DeleteDocumentPermission),
  });
  const purgeAction = usePurgeDocumentAction({
    documentId,
    businessKey: document?.businessKey,
    allowed: can(session.data, PurgeDocumentPermission),
  });

  // ⚠ Every render makes new menu item elements (closures over this host's state): published each time, only the action row reads them.
  useLayoutEffect(() => {
    publishDocumentMenuItems([
      ...documentLog.menuItems,
      businessKeyChange.menuItem,
      versionMigration.menuItem,
      editAssignments.menuItem,
      deletion.menuItem,
      purgeAction.menuItem,
    ]);
  });
  useEffect(() => () => publishDocumentMenuItems(null), []);

  return (
    <>
      {businessKeyChange.dialog}
      {versionMigration.dialog}
      {editAssignments.drawer}
      {deletion.dialog}
      {purgeAction.dialog}
      {businessKeyChange.refusal}
      {deletion.refusal}
      {documentLog.dialog}
    </>
  );
}
