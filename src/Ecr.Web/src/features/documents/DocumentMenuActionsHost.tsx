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

/** Що потрібно діям меню «More» від сторінки документа. */
export interface DocumentMenuActionsHostProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly yearLayout: boolean;
  readonly document: DocumentSummary | undefined;
  readonly sheets: EditAssignmentsSheets;
  readonly sheetCodes: readonly string[];
}

/**
 * ✎ perf-live-doc96 (бюджет маршруту D-132, CI «Бюджет клієнта» 250,1 КБ): дії меню «More» документа — «History»/«Compare
 * versions», зміна номера справи, перенос на нову версію шаблону, доступ до редагування, видалення чернетки й документа з
 * даними — лінивим чанком, поза першим показом. Ті самі хуки й ті самі права, що й раніше на сторінці: пункти меню
 * публікуються рядку дій (`documentMenuItems`), діалоги, шторка й банери відмов — тут, на місці, де їх малювала сторінка.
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
    // ✎ P-1129-ACCESS (AC-6): право — рішення сервера на картці (власник видаляє власну чернетку без `Document.Delete`).
    allowed: document?.canDelete ?? can(session.data, DeleteDocumentPermission),
  });
  const purgeAction = usePurgeDocumentAction({
    documentId,
    businessKey: document?.businessKey,
    allowed: can(session.data, PurgeDocumentPermission),
  });

  // ⚠ Кожен рендер — нові елементи пунктів (замикання на стан цього хоста): публікуються щоразу, читає лише рядок дій.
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
