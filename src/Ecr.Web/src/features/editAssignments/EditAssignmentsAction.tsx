import { Suspense, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { can, useSession, type MeDto } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { useUrlState } from '@/shared/ui/useUrlState';
import type { ParticipantSheet } from './ParticipantDialogs';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * The drawer itself (and the wizard, matrix) — as a separate chunk: `DocumentPage` is under the budget limit (`D-132`),
 * needed only by someone who opened «Edit access». Style — as `VersionMigrationAction`.
 */
const loadDrawer = () => import('./EditAssignmentsDrawer');
const EditAssignmentsDrawer = lazyPart(async () => ({ default: (await loadDrawer()).EditAssignmentsDrawer }), InlineNotLoaded);

/** The drawer's `?panel=`; the constant is duplicated deliberately, so as not to pull the chunk into the page's static graph. */
const PanelId = 'edit-assignments';

/** The drawer's URL parameter — the same as `DetailPanelParam` in `shared/ui/DetailDrawer.tsx`. */
const DetailPanelParam = 'panel';

interface EditAssignmentsActionArgs {
  readonly documentId: number;
  readonly document: DocumentSummary | undefined;
  /** Sheets with tables (D-443: the participant's scope — a document, sheet or table). */
  readonly sheets: readonly ParticipantSheet[];
}

interface EditAssignmentsAction {
  /** The «More» menu item; `null` if there is no project write right. */
  readonly menuItem: JSX.Element | null;

  /** The drawer; `null` until it has been opened at least once. */
  readonly drawer: JSX.Element | null;
}

/**
 * Whether to show the entry: a decision of the SERVER (`DocumentSummary.canManageEditAccess` = author ∨ project `Manage`, the same
 * function as in the `edit-assignments` handlers) plus «not simulation» and a visible document. The client does not invent its own gate:
 * the previous heuristic by grants let a non-author with `Write` into the drawer (403).
 */
export function canOpenEditAssignments(me: MeDto | undefined, document: DocumentSummary | undefined): boolean {
  if (document === undefined || me === undefined) return false;
  if (me.isSimulation || !can(me, 'Document.View')) return false;

  // ✎ P-1129-ACCESS: an approver (owner or superuser) opens the same drawer — without issuing handovers.
  return document.canManageEditAccess === true || document.canReviewEditAccess === true;
}

/**
 * «Edit access» (month handover to a third party): the «More → Edit access» item and a lazy drawer.
 */
export function useEditAssignmentsAction({ documentId, document, sheets }: EditAssignmentsActionArgs): EditAssignmentsAction {
  const session = useSession();
  // ⚠ `?panel=` directly, not `useDetailPanel` from `shared/ui/DetailDrawer`: that module carries the drawer itself (Mantine
  // `Drawer`), and the menu item would pull it into the document route chunk (`D-132`), although the drawer is lazy.
  const [panel, setPanel] = useUrlState(DetailPanelParam);
  const [everOpened, setEverOpened] = useState(false);

  const allowed = canOpenEditAssignments(session.data, document);
  const open = panel === PanelId;
  if (open && !everOpened) setEverOpened(true);

  const menuItem = allowed ? (
    <Menu.Item onClick={() => setPanel(PanelId)} onPointerEnter={() => preloadPart(loadDrawer)} data-edit-access="">
      {t('editAssign.menu')}
    </Menu.Item>
  ) : null;

  const drawer =
    allowed && (open || everOpened) ? (
      <Suspense fallback={null}>
        <EditAssignmentsDrawer documentId={documentId} sheets={sheets} />
      </Suspense>
    ) : null;

  return { menuItem, drawer };
}
