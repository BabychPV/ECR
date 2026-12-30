import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useEffect, useRef, useState, type JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import type { CellConflictDto, TableSliceDto } from '@/api/types';
import { Banner } from '@/shared/ui/Banner';
import { t } from '@/shared/i18n';
import { cellText } from './cellValue';
import { ConflictPanel } from './ConflictPanel';
import { ensureRows, loadedSliceOf, rowPositionIn } from './paging/pagedRows';
import { rowIndexOf } from './rowIndex';
import { isOpaqueRowKey } from './rowKeyText';
import {
  keepLostEdits,
  peekLostEdits,
  restorableCount,
  unsavedCount,
  type LostEdits,
  type RestoreSlice,
} from './lostEdits';
import {
  applyRestorePlan,
  dropRetypedEdits,
  dropSavedEdits,
  overCurrent,
  planRestore,
  slicesOf,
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

/** How the restore ended; `conflicts` wait for the person's decision and stay in the trace `lost`. */
interface RestoreOutcome {
  readonly lost: LostEdits;
  readonly applied: number;
  /** "Only X of Y were kept" - the trace had no room for all values; empty when it had. */
  readonly notKept: string;
  readonly conflicts: readonly RestoreConflict[];
}

/**
 * The edited rows as they are on the server now, with the table's columns; `null` - could not be read.
 *
 * ⛔ A read from the SERVER, not the cache. The table in the cache lives five minutes (`SliceStaleTime`), and on it the version
 * check would become a fiction: we would compare the edit's `baseVersion` with what was in the cache BEFORE the session broke,
 * i.e. with itself.
 *
 * ✎ Paging (DESIGN §3): only the EDITED rows (`POST …/rows/by-keys`), not the whole table - they may sit on pages never loaded.
 * A row absent from the result is gone: everything asked for has just been answered. What is read stays in the cache (rows by key),
 * so the restored edits are then saved with these versions.
 */
async function loadSlice(
  queryClient: QueryClient,
  documentId: number,
  slice: RestoreSlice,
): Promise<TableSliceDto | null> {
  const at = { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey };
  const keys = [...new Set(slice.edits.map((edit) => edit.rowKey))];
  try {
    await ensureRows(queryClient, documentId, at, keys, { fresh: true });
    const table = loadedSliceOf(queryClient, at);
    if (table === undefined) return null;
    const edited = new Set(keys);

    return { ...table, rows: table.rows.filter((row) => edited.has(row.rowKey)) };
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

  /** The document and the owner on screen now; `null` - the page has been left. */
  const onScreen = useRef<string | null>(null);
  useEffect(() => {
    onScreen.current = `${String(documentId)}:${String(userId)}`;

    return () => {
      onScreen.current = null;
    };
  }, [documentId, userId]);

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

    // ⛔ fx-e2e-grid-unload-leave: some of the edits may have reached the server - first find out what did not.
    const found = peekLostEdits(userId, documentId);
    let stale = false;
    setLost(null);
    setOutcome(null);
    if (found === null) return;

    void loadSlices(queryClient, documentId, found.slices).then((sliceOf) => {
      if (stale) return;

      const slices = dropSavedEdits(found.slices, sliceOf);
      keepLostEdits(userId, found, slices);
      if (slices.length > 0) setLost({ ...found, slices, count: unsavedCount(slices) });
    });

    return () => {
      stale = true;
    };
  }, [documentId, queryClient, userId]);

  async function apply(current: LostEdits, owner: number): Promise<void> {
    setBusy(true);

    try {
      const sliceOf = await loadSlices(queryClient, documentId, current.slices);

      // ⛔ The page was left while a large table was being read: there is nowhere to restore into, the trace stays.
      if (onScreen.current !== `${String(documentId)}:${String(owner)}`) return;

      // ⚠ A request may have arrived after the offer was shown: what is saved by now is not a conflict.
      const plan = planRestore(dropRetypedEdits(dropSavedEdits(current.slices, sliceOf)), sliceOf);
      const applied = applyRestorePlan(plan);

      // ⛔ Only the restored edits leave the trace. A conflict waits for the person's decision in the panel, an unread
      // table - for another "Restore": erasing either would lose a value nobody has seen.
      const waiting = [...(outcome?.conflicts ?? []), ...plan.conflicts];
      const unread = slicesOf(waiting.filter((conflict) => conflict.reason === 'unavailable'));
      keepLostEdits(owner, current, slicesOf(waiting));
      setLost(unread.length === 0 ? null : { ...current, slices: unread, count: unsavedCount(unread) });
      setOutcome({
        lost: current,
        applied: (outcome?.applied ?? 0) + applied,
        notKept: notKeptText(current) || (outcome?.notKept ?? ''),
        conflicts: waiting.filter((conflict) => conflict.reason !== 'unavailable'),
      });
    } finally {
      setBusy(false);
    }
  }

  /** The person has seen both values of these cells and decided. */
  function decide(current: RestoreOutcome, decided: readonly RestoreConflict[], keepMine: boolean): void {
    if (userId === undefined) return;

    // A row that is gone has nowhere to be written: it stays on screen until it is dismissed.
    const answered = keepMine ? decided.filter((conflict) => conflict.reason === 'version') : decided;
    const applied = keepMine ? applyRestorePlan({ applied: answered.map(overCurrent) }) : 0;
    const conflicts = current.conflicts.filter((conflict) => !answered.includes(conflict));

    keepLostEdits(userId, current.lost, [...slicesOf(conflicts), ...(lost?.slices ?? [])]);
    setOutcome({ ...current, applied: current.applied + applied, conflicts });
  }

  // ✎ DOCUX L7: restore summary - in the messages row (the values to choose from - in the Status tab).
  const result = outcome !== null && (
    <NoticeSlot
      id="restore-edits-result"
      priority={1}
      tone={outcome.conflicts.length === 0 ? 'info' : 'warning'}
      text={outcomeText(outcome)}
      // ⛔ With conflicts there is no plain "close": they are answered in the panel, next to the server's values.
      {...(outcome.conflicts.length === 0 ? { onDismiss: () => setOutcome(null) } : { blocking: true })}
      testId="notice-restore-result"
    >
      {outcomeBanner(outcome, () => setOutcome(null), queryClient, (decided, keepMine) => decide(outcome, decided, keepMine))}
    </NoticeSlot>
  );

  if (lost === null) return <>{result}</>;

  const stored = restorableCount(lost);
  // ⛔ The one-line notice names what was not kept too: "Restore" is pressed right there, without opening the details.
  const summary = [stored === 0 ? '' : t('document.restoreEdits.text', { count: stored }), notKeptText(lost)]
    .filter((part) => part !== '')
    .join(' ');
  const discard = (): void => {
    if (userId === undefined) return;
    // Conflicts still on screen are not part of this refusal.
    keepLostEdits(userId, lost, slicesOf(outcome?.conflicts ?? []));
    setLost(null);
  };
  const restore = (): void => {
    if (userId === undefined || busy) return;
    void apply(lost, userId);
  };

  // ✎ DOCUX L7 (priority 1): edits that died with the session - a human decision is needed before work (`blocking`).
  return (
    <>
    {result}
    <NoticeSlot
      id="restore-edits"
      priority={1}
      blocking
      tone="warning"
      text={summary}
      // ⛔ "Discard" is only in the details, under the list of values: a refusal of edits nobody has seen is a loss.
      // No value was kept - there is nothing to restore or to list, only the number above.
      actions={[
        stored === 0
          ? { label: t('document.restoreEdits.discard'), run: discard }
          : { label: t('document.restoreEdits.apply'), run: restore, testId: 'notice-restore-apply' },
      ]}
      testId="notice-restore-edits"
    >
    <Banner
      tone="warning"
      testId="restore-edits"
      title={t('document.restoreEdits.title')}
      text={
        <Stack gap="xs">
          <Text size="sm">{summary}</Text>

          {/* One text node, not a component per value: the trace holds thousands. */}
          <Text size="sm" style={{ whiteSpace: 'pre-line' }} data-testid="restore-edits-values">
            {lost.slices
              .flatMap(({ tableInstanceId, periodKey, edits }) =>
                edits.map((edit) => typedText(queryClient, { tableInstanceId, periodKey, edit })),
              )
              .join('\n')}
          </Text>
        </Stack>
      }
      actions={[
        {
          label: t('document.restoreEdits.discard'),
          onClick: discard,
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
    </>
  );
}

/**
 * "Only X of Y changes were kept" - or nothing when all were.
 *
 * ⚠ The difference between "was unsaved" and "fit into the trace" is stated aloud: a silent "restored 500" where
 * there were 640 edits is the same silent loss this whole mechanism exists against.
 */
function notKeptText(lost: LostEdits): string {
  const count = restorableCount(lost);

  return lost.count > count ? t('document.restoreEdits.partial', { count, total: lost.count }) : '';
}

function outcomeText({ applied, notKept }: RestoreOutcome): string {
  const text = t('document.restoreEdits.applied', { count: applied });

  return notKept === '' ? text : `${text}. ${notKept}`;
}

type EditAddress = Pick<RestoreConflict, 'tableInstanceId' | 'periodKey' | 'edit'>;

function cachedSlice(queryClient: QueryClient, item: EditAddress): TableSliceDto | undefined {
  return loadedSliceOf(queryClient, item);
}

/** The typed value with its cell. */
function typedText(queryClient: QueryClient, item: EditAddress): string {
  const value = item.edit.isEmpty || item.edit.value === null ? t('grid.conflictNoValue') : cellText(item.edit.value);

  return `${rowText(queryClient, item)} · ${columnText(queryClient, item)}: ${value}`;
}

function columnText(queryClient: QueryClient, item: EditAddress): string {
  const { columnCode } = item.edit;

  return cachedSlice(queryClient, item)?.columns.find((column) => column.code === columnCode)?.header ?? columnCode;
}

/**
 * ✎ integ-row-label-messages: conflict row for the sentence "Row {rowKey}, column …": a short code - as is; the technical
 * GUID - the row number. ✎ Paging: the number is known only for a row on a loaded page; a row read by key is named by its label,
 * without one - by the end of its key: enough to tell two such rows apart, not 32 characters.
 */
function rowText(queryClient: QueryClient, item: EditAddress): string {
  const rowKey = item.edit.rowKey;
  if (!isOpaqueRowKey(rowKey)) return rowKey;

  const slice = cachedSlice(queryClient, item);
  const index = rowPositionIn(slice, rowKey);
  if (index >= 0) return String(index + 1);
  const label = (slice === undefined ? undefined : rowIndexOf(slice).get(rowKey))?.label?.trim() ?? '';

  return label === '' ? t('grid.rowUnnamed', { mark: rowKey.slice(-4) }) : label;
}

/**
 * Restore summary: how many were returned, and the choice for the rest.
 *
 * ⛔ The same panel as for a save conflict in the grid: the typed value next to the current one, "Keep mine" or
 * "Discard mine". One panel per table: the decision is about the values the person sees together.
 */
function outcomeBanner(
  outcome: RestoreOutcome,
  dismiss: () => void,
  queryClient: QueryClient,
  decide: (conflicts: readonly RestoreConflict[], keepMine: boolean) => void,
): JSX.Element {
  const applied = outcomeText(outcome);
  if (outcome.conflicts.length === 0) {
    return (
      <Banner
        tone="success"
        testId="restore-edits-result"
        title={applied}
        dismiss={{ label: t('document.restoreEdits.close'), onDismiss: dismiss }}
      />
    );
  }

  return (
    <Stack gap="xs" data-testid="restore-edits-result">
      <Text size="sm">{applied}</Text>
      {slicesOf(outcome.conflicts).map(({ tableInstanceId, periodKey, items }) => (
        <Stack key={`${String(tableInstanceId)}:${String(periodKey)}`} gap="xs" data-testid="restore-edits-conflict">
          <ConflictPanel
            conflict={{ conflicts: items.map(conflictItem), more: 0 }}
            rowLabel={(rowKey) => items.filter((item) => item.edit.rowKey === rowKey).map((item) => rowText(queryClient, item))[0] ?? rowKey}
            columnHeader={(code) => items.filter((item) => item.edit.columnCode === code).map((item) => columnText(queryClient, item))[0] ?? code}
            columnOf={(code) => {
              const [first] = items;
              const column = first === undefined ? undefined : cachedSlice(queryClient, first)?.columns.find((candidate) => candidate.code === code);

              return column === undefined ? undefined : { column };
            }}
            busy={false}
            onKeepMine={() => decide(items, true)}
            onDiscardMine={() => decide(items, false)}
          />
          {/* The panel only says that the row is gone; the value must be seen before it is dismissed. */}
          {items
            .filter((item) => item.reason === 'gone')
            .map((item) => (
              <Text key={editKey(item)} size="sm">
                {typedText(queryClient, item)}
              </Text>
            ))}
        </Stack>
      ))}
    </Stack>
  );
}

/** The conflict as the save panel knows it; who changed the cell and when is not in the slice. */
function conflictItem(conflict: RestoreConflict): CellConflictDto {
  return {
    rowKey: conflict.edit.rowKey,
    columnCode: conflict.edit.columnCode,
    currentVersion: conflict.currentVersion ?? '',
    yourValue: conflict.edit.isEmpty ? null : conflict.edit.value,
    theirValue: conflict.currentValue ?? null,
    theirChangedAt: null,
    theirOrigin: null,
    theirUser: null,
  } as CellConflictDto;
}

function editKey(item: EditAddress): string {
  return [item.tableInstanceId, item.periodKey, item.edit.rowKey, item.edit.columnCode].join(':');
}
