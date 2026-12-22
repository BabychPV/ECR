import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useEffect, useState, type JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { fetchTableSlice } from './sliceFetch';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { Banner } from '@/shared/ui/Banner';
import { t } from '@/shared/i18n';
import { isOpaqueRowKey } from './rowKeyText';
import {
  clearLostEdits,
  peekLostEdits,
  restorableCount,
  type LostEdits,
  type RestoreSlice,
} from './lostEdits';
import {
  applyRestorePlan,
  dropSavedEdits,
  planRestore,
  type RestoreConflict,
} from './restoreEdits';

/**
 * A proposal to restore edits that died together with the session (`FR-3.6`,
 * `D14-12` step 3; mockup `docs/design/hybrid/screen-document.js:342`).
 *
 * ⛔ Why this lives on the DOCUMENT, not on the login page. An edit cannot be
 * put into the unsaved store until the document is on screen: the store
 * is bound to one document (`pendingStore.openDocument`), and a write to
 * it from another page would either vanish or go to the wrong
 * document. The login page only SAYS that there is something to restore, and leads to where
 * that is possible.
 *
 * ⚠ How many keys are registered in the catalog - none: the `document.restoreEdits.*` rows
 * are added by the integrator in `09-seed.sql`; until then marked keys (`⟦…⟧`) are visible. This is a
 * conscious debt, named in the PR description, not an oversight.
 */
interface RestoreEditsBannerProps {
  readonly documentId: number;

  /**
   * Session owner; `undefined` - the profile has not arrived yet.
   *
   * ⛔ Without it the banner is not drawn at all. The trace lies under a key with
   * `userId`, and "show until we know whose" here would mean showing the first thing
   * that turns up - i.e., on a shared computer, someone else's reporting numbers.
   */
  readonly userId?: number | undefined;
}

/** How the restore ended. */
interface RestoreOutcome {
  readonly applied: number;
  readonly conflicts: readonly RestoreConflict[];
}

/** How many conflicts to list by name before collapsing into a number. */
const ShownConflicts = 20;

/**
 * Fresh slice with its row versions; `null` - could not be read.
 *
 * ⛔ `fetchQuery` with `staleTime: 0`, not `getQueryData`. The slice in the cache lives
 * five minutes (`SliceStaleTime`), and on it the version check would become
 * a fiction: we would compare the edit's `baseVersion` with what was in the cache BEFORE
 * the session broke, i.e. with itself. The price is one `GET` per slice, and it is paid
 * exactly when the person pressed "Restore".
 *
 * ⚠ The address is the same as in `DocumentGrid` (`tableInstanceId` already determines
 * the period, the server does not read `?periodKey=`), and the cache key is the same: what is read here
 * is not wasted, but goes to the grid when it mounts.
 */
async function loadSlice(
  queryClient: QueryClient,
  documentId: number,
  slice: RestoreSlice,
): Promise<TableSliceDto | null> {
  try {
    return await queryClient.fetchQuery({
      queryKey: queryKeys.slices.one(slice.tableInstanceId, slice.periodKey),
      queryFn: () => fetchTableSlice(documentId, slice.tableInstanceId),
      staleTime: 0,
    });
  } catch {
    // Specifically `null`, not an empty map: "we do not know" and "there are no rows" are
    // different statements, and the second would allow applying edits that create
    // rows we have not seen.
    return null;
  }
}

/** Fresh slices of the trace by address; an unread slice is `null`. */
async function loadSlices(
  queryClient: QueryClient,
  documentId: number,
  slices: readonly RestoreSlice[],
): Promise<(tableInstanceId: number, periodKey: number) => TableSliceDto | null> {
  const loaded = new Map<string, TableSliceDto | null>();
  for (const slice of slices) {
    loaded.set(
      `${String(slice.tableInstanceId)}:${String(slice.periodKey)}`,
      await loadSlice(queryClient, documentId, slice),
    );
  }

  return (tableInstanceId, periodKey) => loaded.get(`${String(tableInstanceId)}:${String(periodKey)}`) ?? null;
}

export function RestoreEditsBanner({ documentId, userId }: RestoreEditsBannerProps): JSX.Element {
  const queryClient = useQueryClient();
  const [lost, setLost] = useState<LostEdits | null>(null);
  const [outcome, setOutcome] = useState<RestoreOutcome | null>(null);
  const [busy, setBusy] = useState(false);

  /*
   * ⚠ The trace is read EVERY time the owner becomes known or the
   * document changes, and only the person's OWN: someone else's cannot be reached even theoretically - the key carries
   * `userId`. A trace of another document is not shown: returning edits of
   * document #7 on the screen of document #9 is pointless.
   */
  useEffect(() => {
    if (userId === undefined) {
      setLost(null);
      return;
    }

    const found = peekLostEdits(userId);
    if (found === null || found.documentId !== documentId) {
      setLost(null);
      return;
    }
    if (found.unconfirmed !== true) {
      setLost(found);
      return;
    }

    // ⛔ fx-e2e-grid-unload-leave: the page left without an answer - first find out what really did not arrive.
    let stale = false;
    setLost(null);
    void loadSlices(queryClient, documentId, found.slices).then((sliceOf) => {
      if (stale) return;

      const slices = dropSavedEdits(found.slices, sliceOf);
      const missing = { ...found, slices, count: found.count - restorableCount(found) + restorableCount({ ...found, slices }) };
      if (missing.count === 0) clearLostEdits(userId);
      else setLost(missing);
    });

    return () => {
      stale = true;
    };
  }, [documentId, queryClient, userId]);

  async function apply(current: LostEdits, owner: number): Promise<void> {
    setBusy(true);

    try {
      const sliceOf = await loadSlices(queryClient, documentId, current.slices);

      // ⚠ An unconfirmed request may have arrived after the offer was shown: what is saved by now is not a conflict.
      const slices = current.unconfirmed === true ? dropSavedEdits(current.slices, sliceOf) : current.slices;
      const plan = planRestore(slices, (tableInstanceId, periodKey) => {
        const slice = sliceOf(tableInstanceId, periodKey);

        return slice === null ? null : new Map(slice.rows.map((row) => [row.rowKey, row.rowVersion]));
      });

      const applied = applyRestorePlan(plan);

      // ⛔ The trace is erased AFTER applying and in any case: the edits are already
      // either in the unsaved store or named a conflict on screen.
      // Leaving it would mean offering the same thing a second time - and the second time
      // on top of one's own, just restored values.
      clearLostEdits(owner);
      setLost(null);
      setOutcome({ applied, conflicts: plan.conflicts });
    } finally {
      setBusy(false);
    }
  }

  // ✎ DOCUX L7: restore summary - in the messages row (the list of conflicts - in Status).
  if (lost === null) {
    if (outcome === null) return <></>;
    return (
      <NoticeSlot
        id="restore-edits-result"
        priority={1}
        tone={outcome.conflicts.length === 0 ? 'info' : 'warning'}
        text={t('document.restoreEdits.applied', { count: outcome.applied })}
        onDismiss={() => setOutcome(null)}
        testId="notice-restore-result"
      >
        {outcomeBanner(outcome, () => setOutcome(null), queryClient)}
      </NoticeSlot>
    );
  }

  const stored = restorableCount(lost);
  const discard = (): void => {
    if (userId !== undefined) clearLostEdits(userId);
    setLost(null);
  };
  const restore = (): void => {
    if (userId === undefined || busy) return;
    void apply(lost, userId);
  };

  // ✎ DOCUX L7 (priority 1): edits that died with the session - a human decision is needed before work (`blocking`).
  return (
    <NoticeSlot
      id="restore-edits"
      priority={1}
      blocking
      tone="warning"
      text={t('document.restoreEdits.text', { count: stored })}
      actions={[
        { label: t('document.restoreEdits.apply'), run: restore, testId: 'notice-restore-apply' },
        { label: t('document.restoreEdits.discard'), run: discard },
      ]}
      testId="notice-restore-edits"
    >
    <Banner
      tone="warning"
      testId="restore-edits"
      title={t('document.restoreEdits.title')}
      text={
        <Stack gap="xs">
          <Text size="sm">{t('document.restoreEdits.text', { count: stored })}</Text>

          {/* ⚠ The difference between "was unsaved" and "fit into the trace" is stated
              aloud. A silent "restore 500" where there were 640 edits is the
              same silent loss this whole mechanism exists against. */}
          {lost.count > stored && (
            <Text size="sm">
              {t('document.restoreEdits.partial', { count: stored, total: lost.count })}
            </Text>
          )}
        </Stack>
      }
      actions={[
        {
          label: t('document.restoreEdits.discard'),
          onClick: () => {
            if (userId !== undefined) clearLostEdits(userId);
            setLost(null);
          },
        },
        {
          // ⚠ The label does NOT change while the slices are read: a separate catalog
          // row for a second of waiting is one more key that someone has to
          // add and translate into three languages. A repeated press is cut off by
          // `busy` below.
          label: t('document.restoreEdits.apply'),
          variant: 'filled',
          onClick: () => {
            if (userId === undefined || busy) return;
            void apply(lost, userId);
          },
        },
      ]}
    />
    </NoticeSlot>
  );
}

/**
 * ✎ integ-row-label-messages: conflict row for the sentence "Row {rowKey}, column …": a short code - as is; the technical
 * GUID - the row number from the fresh slice (just read by the version check), none - "…", not 32 characters.
 */
function conflictRowText(queryClient: QueryClient, conflict: RestoreConflict): string {
  const rowKey = conflict.edit.rowKey;
  if (!isOpaqueRowKey(rowKey)) return rowKey;

  const slice = queryClient.getQueryData<TableSliceDto>(queryKeys.slices.one(conflict.tableInstanceId, conflict.periodKey));
  const index = slice?.rows.findIndex((row) => row.rowKey === rowKey) ?? -1;

  return index >= 0 ? String(index + 1) : '…';
}

/**
 * Restore summary: how many were returned and what was skipped.
 *
 * ⛔ Conflicts are shown SEPARATELY and by name. "Restored 2 of 3" without a list
 * leads to no action: the person does not know which cell to enter again, and
 * would have to search for it by eye across the whole sheet.
 */
function outcomeBanner(outcome: RestoreOutcome | null, dismiss: () => void, queryClient: QueryClient): JSX.Element {
  if (outcome === null) return <></>;

  const conflicts = outcome.conflicts;

  return (
    <Banner
      tone={conflicts.length === 0 ? 'success' : 'warning'}
      testId="restore-edits-result"
      title={t('document.restoreEdits.applied', { count: outcome.applied })}
      dismiss={{ label: t('document.restoreEdits.close'), onDismiss: dismiss }}
      text={
        conflicts.length === 0 ? undefined : (
          <Stack gap="xs">
            <Text size="sm">
              {t('document.restoreEdits.conflicts', { count: conflicts.length })}
            </Text>

            {conflicts.slice(0, ShownConflicts).map((conflict) => (
              <Text key={conflictKey(conflict)} size="sm" data-testid="restore-edits-conflict">
                {t(
                  conflict.reason === 'version'
                    ? 'document.restoreEdits.conflictRow'
                    : 'document.restoreEdits.unavailableRow',
                  {
                    rowKey: conflictRowText(queryClient, conflict),
                    columnCode: conflict.edit.columnCode,
                    // ⚠ Versions are optimistic-locking rows, not dates; they tell the person
                    // nothing, and that is why they are not in the text. What
                    // the person can do is enter the value again, and that is what is
                    // named in the catalog row.
                  },
                )}
              </Text>
            ))}

            {conflicts.length > ShownConflicts && (
              <Text size="sm">
                {t('document.restoreEdits.more', { count: conflicts.length - ShownConflicts })}
              </Text>
            )}
          </Stack>
        )
      }
    />
  );
}

function conflictKey(conflict: RestoreConflict): string {
  return [
    conflict.tableInstanceId,
    conflict.periodKey,
    conflict.edit.rowKey,
    conflict.edit.columnCode,
  ].join(':');
}
