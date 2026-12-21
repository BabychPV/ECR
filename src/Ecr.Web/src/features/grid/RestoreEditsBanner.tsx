import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useEffect, useState, type JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { ensureRows, loadedSliceOf } from './paging/pagedRows';
import { findLoadedRow } from './paging/pageCache';
import { rowPositionIn } from './paging/pagedSource';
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
  planRestore,
  type RestoreConflict,
  type SliceVersions,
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
 * Fresh versions of the rows the edits name; `null` - could not be read.
 *
 * ⛔ A read from the SERVER, not the cache. The table in the cache lives five minutes (`SliceStaleTime`), and on it the version
 * check would become a fiction: we would compare the edit's `baseVersion` with what was in the cache BEFORE the session broke,
 * i.e. with itself. The price is one request per table (≤ `MaxRowsPerRequest` rows), paid exactly when the person pressed "Restore".
 *
 * ✎ Paging (DESIGN §3): only the EDITED rows (`POST …/rows/by-keys`), not the whole slice - they may sit on pages never loaded.
 * What is read goes into the cache (rows by key), so the restored edits are then saved with these versions.
 */
async function loadVersions(
  queryClient: QueryClient,
  documentId: number,
  slice: RestoreSlice,
): Promise<SliceVersions> {
  const at = { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey };
  const keys = [...new Set(slice.edits.map((edit) => edit.rowKey))];
  try {
    await ensureRows(queryClient, documentId, at, keys, { fresh: true });
    const versions = new Map<string, string>();
    for (const rowKey of keys) {
      const found = findLoadedRow(queryClient, at, rowKey, true);
      if (found !== undefined) versions.set(rowKey, found.row.rowVersion);
    }

    return versions;
  } catch {
    // Specifically `null`, not an empty map: "we do not know" and "there are no rows" are
    // different statements, and the second would allow applying edits that create
    // rows we have not seen.
    return null;
  }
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
    setLost(found !== null && found.documentId === documentId ? found : null);
  }, [documentId, userId]);

  async function apply(current: LostEdits, owner: number): Promise<void> {
    setBusy(true);

    try {
      const versions = new Map<string, SliceVersions>();
      for (const slice of current.slices) {
        versions.set(
          `${String(slice.tableInstanceId)}:${String(slice.periodKey)}`,
          await loadVersions(queryClient, documentId, slice),
        );
      }

      const plan = planRestore(
        current.slices,
        (tableInstanceId, periodKey) =>
          versions.get(`${String(tableInstanceId)}:${String(periodKey)}`) ?? null,
      );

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

  // ✎ Paging: the position comes from a loaded page; a row read only by key has none known here.
  const slice = loadedSliceOf(queryClient, { tableInstanceId: conflict.tableInstanceId, periodKey: conflict.periodKey });
  const index = rowPositionIn(slice, rowKey);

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
