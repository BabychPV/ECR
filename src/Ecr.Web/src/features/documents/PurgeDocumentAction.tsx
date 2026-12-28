import { Suspense, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/** /** ✎ 29.11 (document-purge): the dialog is a separate chunk; only the menu item stays in the route (D-132). */
const loadPurgeDocumentModal = () => import('./PurgeDocumentModal');
const PurgeDocumentModal = lazyPart(loadPurgeDocumentModal, DialogNotLoaded);

/** /** The permission under which the server accepts `POST /api/v1/documents/{id}/purge` (global, SystemAdministrator only). */
export const PurgeDocumentPermission = 'Project.DeleteWithData';

interface PurgeDocumentActionArgs {
  readonly documentId: number;
  /** The document key; `undefined` — the document has not arrived yet: no item. */
  readonly businessKey: string | undefined;
  /** Whether the session has the `Project.DeleteWithData` permission. */
  readonly allowed: boolean;
}

interface PurgeDocumentAction {
  /** The "More" menu item; `null` if there is no action. */
  readonly menuItem: JSX.Element | null;
  /** The dialog is SEPARATE from the item: the menu unmounts its content as soon as it closes (like `useDeleteDocumentAction`). */
  readonly dialog: JSX.Element | null;
}

/**
 * The "Delete document with data…" action on the document page — for an administrator, a document in any state (unlike
 * "Delete draft"). Preview, reason and the typed key — in the dialog.
 */
export function usePurgeDocumentAction({ documentId, businessKey, allowed }: PurgeDocumentActionArgs): PurgeDocumentAction {
  const [opened, setOpened] = useState(false);
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);

  const shown = allowed && businessKey !== undefined;

  const menuItem = shown ? (
    <Menu.Item
      color="statusError"
      data-purge-document=""
      onClick={() => setOpened(true)}
      onPointerEnter={() => preloadPart(loadPurgeDocumentModal)}
    >
      {t('documents.purge.menu')}
    </Menu.Item>
  ) : null;

  const dialog =
    shown && everOpened ? (
      <Suspense fallback={null}>
        <PurgeDocumentModal documentId={documentId} code={businessKey} opened={opened} onClose={() => setOpened(false)} />
      </Suspense>
    ) : null;

  return { menuItem, dialog };
}
