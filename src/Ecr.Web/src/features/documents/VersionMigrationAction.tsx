import { Suspense, useRef, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { hasDocumentGrant } from './projectGrant';
import { MigrateDocumentVersionPermission } from './versionMigrationApi';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * The dialog itself — a separate chunk.
 *
 * ⛔ Not "just in case": with the dialog in the static graph the `DocumentPage` route
 * reached 255.4 KB gzip against a limit of 250 (`D-132`, `check-bundle-budget.mjs`) —
 * `SegmentedControl`, `Table` and the dialog itself are needed only by whoever opened
 * the migration. The style — `loadX`/`lazy(async () => ...)`, as in `DocumentPage.tsx`.
 */
const loadVersionMigrationHost = () => import('./VersionMigrationHost');
const VersionMigrationHost = lazyPart(loadVersionMigrationHost, DialogNotLoaded);

interface VersionMigrationActionArgs {
  readonly documentId: number;

  /** `undefined` — the document has not arrived yet: no item. */
  readonly document: DocumentSummary | undefined;
}

interface VersionMigrationAction {
  /** Menu item "More" of the document page; `null` if there is no right. */
  readonly menuItem: JSX.Element | null;

  /** The dialog — separate from the item: the menu unmounts its content as soon as it closes. */
  readonly dialog: JSX.Element | null;
}

/**
 * "Migrate to a new template version" (FR-7.5): a menu item guarded by the right
 * `Template.Edit` and a lazy dry-run and migration dialog
 * (`VersionMigrationDialog.tsx`).
 *
 * ⚠ The dialog is mounted only open and unmounted on close — every
 * opening starts with a clean choice and without a report.
 */
export function useVersionMigrationAction({ documentId, document }: VersionMigrationActionArgs): VersionMigrationAction {
  const session = useSession();
  const [opened, setOpened] = useState(false);

  // ✎ b18 D-132: the migration job, its completion and the dialog itself live in `VersionMigrationHost` (a separate chunk, D-2): the host
  // stays mounted after the first opening, so completion survives closing the dialog.
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);
  // P3 (AU-13 pass B): the dialog unmounts at once, and the menu item disappears with the menu - Esc left focus on BODY.
  // The trigger is the menu button the dialog was opened from (`aria-labelledby` of the Mantine dropdown); we return focus to it.
  const trigger = useRef<HTMLElement | null>(null);

  // ⛔ L1-08 (HU-11 Q3=A): a server mirror — `Template.Edit` AND the Manage grant on the document's project.
  const allowed =
    can(session.data, MigrateDocumentVersionPermission)
    && document !== undefined
    && hasDocumentGrant(session.data, document, 'Manage')
    // P-1129-ACCESS: version migration is an action over a project: in owner mode only someone who sees all documents.
    && (document.documentAccessMode !== 'OwnerScoped' || document.myAccess === 'ViewAll' || can(session.data, 'Document.ViewAll'));

  const menuItem = allowed ? (
    <Menu.Item
      onClick={(event) => {
        const menu = event.currentTarget.closest('[role="menu"]')?.getAttribute('aria-labelledby');
        trigger.current = menu == null ? null : window.document.getElementById(menu);
        setOpened(true);
      }}
      onPointerEnter={() => preloadPart(loadVersionMigrationHost)}
      data-migrate-version=""
    >
      {t('documents.migrateVersion')}
    </Menu.Item>
  ) : null;

  const dialog = everOpened ? (
    <Suspense fallback={null}>
      <VersionMigrationHost
        documentId={documentId}
        opened={opened}
        allowed={allowed}
        trigger={trigger}
        onOpenedChange={setOpened}
      />
    </Suspense>
  ) : null;

  return { menuItem, dialog };
}
