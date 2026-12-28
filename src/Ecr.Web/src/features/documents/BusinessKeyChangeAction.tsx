import { Suspense, useId, useState, type JSX } from 'react';
import { Menu, Stack, Text } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { can, useSession, type MeDto } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { hasProjectGrant, roleGrantsApply } from './projectGrant';
import { t } from '@/shared/i18n';
import { ChangeDocumentKeyPermission } from './documentActionsApi';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * Mutation, form fields and dialog — a separate chunk (`D-132`, `BusinessKeyChangeHost`); loaded on first open,
 * on hover over the item — in advance. Style — `loadX`/`lazy(async () => ...)`, as in `DocumentPage.tsx`.
 */
const loadBusinessKeyChangeHost = () => import('./BusinessKeyChangeHost');
const BusinessKeyChangeHost = lazyPart(loadBusinessKeyChangeHost, DialogNotLoaded);

/**
 * Whether the user has an effective **Write** grant (or higher) on the project.
 *
 * ⛔ Mirror of the server `GetCurrentUserHandler.LevelForProject` /
 * `AccessProfile.LevelFor(ResourceKind.Project, …)` — exactly the same
 * decision by which `ChangeDocumentKeyHandler` checks the grant before writing
 * (`profile.LevelFor(ResourceKind.Project, document.ProjectId) < GrantLevel.Write`).
 * Do not derive from `SheetActions.effectiveGrant`: that function builds the chain
 * `Project → Sheet → Table:0 → Column:0`, needed ONLY by the three workflow
 * decisions that go through `AccessDecisionService` with `columnDefId: 0`
 * (the file itself explains this). A document key change does not go through such a chain:
 * the server looks EXACTLY at `Project:{id}`, with no fallback levels, — and the client
 * check is narrowed just as deliberately, not to save code.
 *
 * ⚠ A deny wins at any level (FR-6.6), as everywhere: `denies`
 * is checked FIRST.
 */
export function hasProjectWriteGrant(me: MeDto | undefined, projectId: number): boolean {
  return hasProjectGrant(me, projectId, 'Write');
}

// `hasProjectGrant` — in `projectGrant.ts` (without the sheet actions row; route budget, D-132); re-export for existing imports.
export { hasProjectGrant } from './projectGrant';

/**
 * Whether the document, AS FAR AS THE CLIENT KNOWS, has a submitted or approved sheet.
 *
 * ⛔ Mirror of `DocumentKeyChange.EnsureChangeable`: the locker is only submission and
 * approval (`Submitted`/`Approved`) — a rejected sheet and a draft are still
 * in work, the key change does not touch them.
 *
 * ⚠ `sheetStates` always arrives together with `DocumentSummary` (as in
 * `isKnownDraft`, `DeleteDocumentAction.tsx`), so «state unknown» does not occur here
 * until the document itself has loaded: a sheet without a state record is
 * `Draft`, i.e. not locked.
 */
export function hasLockedSheet(sheetStates: Readonly<Record<string, string>>): boolean {
  return Object.values(sheetStates).some((state) => state === 'Submitted' || state === 'Approved');
}

interface BusinessKeyChangeActionArgs {
  readonly documentId: number;

  /** `undefined` — the document has not arrived yet: no button, and no current key either. */
  readonly document: DocumentSummary | undefined;

  /** Period — part of the document cache key (R-A6), needed for invalidation. */
  readonly periodKey: number;
}

interface BusinessKeyChangeAction {
  /**
   * «More» menu item of the document page; `null` if there is no right.
   *
   * ⛔ Not a button in the actions row: key change is a rare action with an audit, and among
   * the daily ones it only overflowed the row (human's screenshot, 1290 px).
   */
  readonly menuItem: JSX.Element | null;

  /** The dialog — SEPARATE from the item: the menu unmounts its content as soon as it closes. */
  readonly dialog: JSX.Element | null;

  /**
   * `rekeyStale` failure banner — under the header, AFTER the dialog closes.
   *
   * ⚠ The other failures (409 duplicate/locked, 422 reason/key) stay
   * INSIDE the dialog — a form that can be fixed and sent again
   * should not be closed (the same choice as in `security/UserAdminActions.tsx`
   * for password reset: a failed password leaves the dialog open). `rekeyStale`
   * is different: the value the request went with is stale, not invalid, —
   * there is nothing to resend the form with until the new key is read.
   */
  readonly refusal: JSX.Element | null;
}

/**
 * The «Change case number» action (document business key, FR-3.9) on the document
 * page.
 *
 * ⛔ The `Document.ChangeKey` right is dangerous: the seed's template grants do not
 * give it, by name only `SystemAdministrator` has it (seed section
 * `FP:sysadmin-rights`, human's decision of 12.10) and roles created by an administrator:
 * the button appears only when the right was granted, and together with it — a Write grant on the project
 * (`hasProjectWriteGrant`), as the server requires.
 *
 * ⚠ Sheets submitted/approved — the button is disabled IN ADVANCE, with a visible
 * reason next to it (the same approach as `DataSourceDrawer.tsx` for
 * `sourceEntities > 0 || collectionSchedules > 0`): client counters could
 * be stale, the server refusal `409 rekeyLocked` remains final.
 */
export function useBusinessKeyChangeAction({
  documentId,
  document,
  periodKey,
}: BusinessKeyChangeActionArgs): BusinessKeyChangeAction {
  const session = useSession();
  const me = session.data;

  const [opened, setOpened] = useState(false);
  // ⚠ The dialog chunk — only after the first open; afterwards the dialog stays mounted so that closing
  // goes through the same `Modal` transition as before.
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);
  // `rekeyStale` from the host: we draw the banner here, outside the dialog.
  const [staleError, setStaleError] = useState<unknown>(null);

  const lockedReasonId = useId();

  const allowed =
    can(me, ChangeDocumentKeyPermission)
    && document !== undefined
    // P-1129-ACCESS: in owner mode the role acts only in the user's own document or with ViewAll (server decision on the card).
    && roleGrantsApply(document)
    && hasProjectWriteGrant(me, document.projectId);

  const locked = document !== undefined && hasLockedSheet(document.sheetStates);

  /*
   * ⚠ A blocked item stays VISIBLE and explains the reason under the label —
   * the same approach as the button before it moved into the menu: hidden without explanation
   * would read as «no right», while the reason here is the state of the sheets.
   */
  const menuItem = allowed ? (
    <Menu.Item
      disabled={locked}
      // ⚠ The item name is only the action label: the blocking reason sits inside
      // the same `<button>` and without an explicit name would merge with it. The reader
      // hears the reason via `aria-describedby`.
      aria-label={t('documents.changeKey')}
      aria-describedby={locked ? lockedReasonId : undefined}
      onClick={() => setOpened(true)}
      onPointerEnter={() => preloadPart(loadBusinessKeyChangeHost)}
      data-change-business-key=""
    >
      {/* ⚠ Only `span`s: a menu item is a `<button>`, and a block `div`/`p`
              inside it is invalid nesting. */}
      <span style={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
        <span>{t('documents.changeKey')}</span>
        {locked && (
          <Text
            component="span"
            id={lockedReasonId}
            size="xs"
            c="dimmed"
            maw={260}
            data-change-key-blocked-reason=""
          >
            {t('documents.changeKeyLockedHint')}
          </Text>
        )}
      </span>
    </Menu.Item>
  ) : null;

  const dialog =
    allowed && everOpened && document !== undefined ? (
      <Suspense fallback={null}>
        <BusinessKeyChangeHost
          documentId={documentId}
          document={document}
          periodKey={periodKey}
          opened={opened}
          onClose={() => setOpened(false)}
          onRefusal={setStaleError}
        />
      </Suspense>
    ) : null;

  const refusal =
    staleError !== null ? (
      <Stack gap="xs" data-change-key-stale="">
        <Text size="sm" c="statusError">
          {t('documents.changeKeyStaleHint')}
        </Text>
        <ErrorAlert error={staleError} />
      </Stack>
    ) : null;

  return { menuItem, dialog, refusal };
}
