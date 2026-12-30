import { Suspense, useCallback, useEffect, useRef, useState, type JSX, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary } from '@/api/types';
import { periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import { sheetStateKey } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { claimPartFailure, preloadPart } from '@/shared/ui/partFailures';
import { sinceSubmissionKey } from '../sinceSubmissionKey';
import { SheetChangesPollMs } from './api';
import { refreshSheetTables } from './refreshSheet';
import type { StatusNotice } from './SheetLiveBanners';
import { eventMonthOf, type LiveLink } from './liveLink';
import { useSheetChanges, type SheetChangesState, type StatusChange } from './useSheetChanges';

// The banners appear only after a poll found another user's change; the live region stays.
const SheetLiveBanners = lazyPart(() => import('./SheetLiveBanners'), PanelNotLoaded);
// What a transition re-reads: asked for once the sheet is on the screen, long before a poll can find one.
const loadTransition = () => import('./statusTransition');

export interface SheetLivePartProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tables: readonly PageTable[];
  readonly link: RefObject<LiveLink>;
  /** The live region of the page; the banners are drawn in it. `null` - not on the screen yet. */
  readonly host: HTMLElement | null;
  readonly busy: boolean;
  readonly onBusy: (busy: boolean) => void;
  /** The chunk did not come (`SheetLiveRefresh`). */
  readonly onFailed: () => void;
}

/**
 * The poll of the change marker, the re-read and the banners of `useSheetLiveRefresh`. A chunk of its own (the budget of the grid chunk, 185 KB gzip);
 * what has to be there before it - the button, Shift+F5, the live region and the first marker - is in `SheetLiveRefresh.tsx`.
 *
 * ⛔ It is mounted once per sheet workspace, at a place that does not move: a new mount starts a new marker, and a change between the last poll and
 * the new marker would never be announced.
 */
export default function SheetLivePart({ documentId, periodKey, tables, link, host, busy, onBusy }: SheetLivePartProps): JSX.Element | null {
  const client = useQueryClient();
  const sheetDefId = tables[0]?.sheetDefId ?? null;
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  const first = useCallback((key: string) => link.current.first.get(key), [link]);
  const pageChanges = useSheetChanges(documentId, sheetDefId, periodKey, sheetCopyId, first);
  // F337: a table of source events may show another month, and the changes of that month are asked for by it.
  const eventMonth = eventMonthOf(tables, periodKey);
  const monthChanges = useSheetChanges(documentId, eventMonth === null ? null : sheetDefId, eventMonth ?? periodKey, sheetCopyId, first);
  const changes = bothChanges(pageChanges, monthChanges);
  const inFlight = useRef(false);

  const tableIds = tables.map((table) => table.tableInstanceId);
  const idsRef = useRef(tableIds);
  idsRef.current = tableIds;
  const tablesRef = useRef(tables);
  tablesRef.current = tables;
  const changesRef = useRef(changes);
  changesRef.current = changes;

  const run = useCallback(
    async (only: Iterable<number> | null): Promise<void> => {
      if (inFlight.current) return;
      inFlight.current = true;
      onBusy(true);
      try {
        if (only === null) {
          // The whole sheet: whatever the banner announced is read too.
          await changesRef.current.rebase();
          await refreshByPeriod(client, periodKey, tablesRef.current, idsRef.current);
        } else {
          changesRef.current.clear();
          await refreshByPeriod(client, periodKey, tablesRef.current, only);
        }
        // The numbers are new, so are the frames of those that aren't the submitted ones (a sheet that isn't submitted has no such query).
        if (sheetDefId !== null) {
          for (const month of new Set([periodKey, ...tablesRef.current.map((table) => periodOfTable(table, periodKey))])) {
            void client.invalidateQueries({ queryKey: sinceSubmissionKey(documentId, month, sheetDefId, sheetCopyId) });
          }
        }
      } finally {
        inFlight.current = false;
        onBusy(false);
      }
    },
    [client, documentId, periodKey, sheetDefId, sheetCopyId, onBusy],
  );

  // From here on the button and the keys call this one; what was pressed while the chunk was loading is done now.
  // ⚠ After the effects of `useSheetChanges`: the chain has begun, and the refresh moves its marker.
  useEffect(() => {
    const own = link.current;
    own.run = run;
    if (own.wanted) {
      own.wanted = false;
      void run(null);
    }

    return () => {
      own.run = null;
    };
  }, [link, run]);

  const status = useStatusTransition(
    documentId,
    periodKey,
    sheetDefId,
    tables[0]?.sheetCode ?? null,
    sheetCopyId,
    changes.statusChange,
  );

  const change = changes.change;
  if (host === null || (status.notice === null && change === null)) return null;

  return createPortal(
    <Suspense fallback={null}>
      <SheetLiveBanners
        sheetDefId={sheetDefId}
        notice={status.notice}
        onDismiss={status.dismiss}
        change={change}
        busy={busy}
        onRefresh={() => void run(change?.tables.keys() ?? null)}
      />
    </Suspense>,
    host,
  );
}

/** Changes by others in the period of the page and in the month a table of source events shows: one banner for both. */
function bothChanges(page: SheetChangesState, month: SheetChangesState): Pick<SheetChangesState, 'change' | 'statusChange' | 'clear' | 'rebase'> {
  const newest = (page.change?.at ?? '') >= (month.change?.at ?? '') ? (page.change ?? month.change) : (month.change ?? page.change);

  return {
    change: newest === null ? null : { ...newest, tables: new Map([...(page.change?.tables ?? []), ...(month.change?.tables ?? [])]) },
    statusChange: page.statusChange,
    clear: () => {
      page.clear();
      month.clear();
    },
    rebase: async () => {
      await Promise.all([page.rebase(), month.rebase()]);
    },
  };
}

/** Every table is read in its own period. */
async function refreshByPeriod(client: QueryClient, periodKey: number, tables: readonly PageTable[], ids: Iterable<number>): Promise<void> {
  const periods = new Map<number, number[]>();
  for (const id of ids) {
    const table = tables.find((candidate) => candidate.tableInstanceId === id);
    const own = table === undefined ? periodKey : periodOfTable(table, periodKey);
    periods.set(own, [...(periods.get(own) ?? []), id]);
  }
  for (const [own, list] of periods) await refreshSheetTables(client, own, list);
}

/** ✎ fx-livestatus-409: how long the state of the previous transition counts as "what the user was last told". */
const FollowUpWindowMs = 2 * SheetChangesPollMs;

/**
 * ✎ LIVE-STATUS: a transition of the sheet seen by the poll → re-read everything that depends on the state
 * (`statusTransition.ts`), then a polite notice — only when the state on the screen really moved (own action in this
 * tab already re-read it; a route step keeps the state: buttons refresh silently).
 */
function useStatusTransition(
  documentId: number,
  periodKey: number,
  sheetDefId: number | null,
  sheetCode: string | null,
  sheetCopyId: number | null,
  transition: StatusChange | null,
): { readonly notice: StatusNotice | null; readonly dismiss: () => void } {
  const client = useQueryClient();
  const [notice, setNotice] = useState<StatusNotice | null>(null);
  const handled = useRef<string | null>(null);
  /** ✎ fx-livestatus-409: the state the user was last told about (or saw) — a fast follow-up transition is compared to it. */
  const known = useRef<{ readonly state: string; readonly at: number } | null>(null);

  useEffect(() => preloadPart(loadTransition), []);

  useEffect(() => {
    setNotice(null);
    known.current = null;
  }, [documentId, periodKey, sheetDefId]);

  useEffect(() => {
    if (transition === null || sheetDefId === null || handled.current === transition.revision) return;
    handled.current = transition.revision;

    // The state the page shows now (`DocumentPage`: a sheet without a row is `Draft`); no summary — unknown.
    const summary = client.getQueryData<DocumentSummary>(queryKeys.document.summary(documentId, periodKey));
    // ✎ RS: a copy has its own key in `sheetStates` (`CODE#sheetCopyId`).
    const shown =
      sheetCode === null || summary === undefined
        ? undefined
        : (summary.sheetStates[sheetStateKey(sheetCode, sheetCopyId)] ?? 'Draft');
    // ✎ fx-livestatus-409: the re-read of the PREVIOUS transition may already have brought this one into the summary
    // (Submitted → Rejected within one beat): compare with the state the user was last told, not only with the cache.
    // Only a recent one (a follow-up beat): later own actions re-read the summary themselves and need no notice.
    const now = Date.now();
    const recent = known.current !== null && now - known.current.at <= FollowUpWindowMs ? known.current.state : undefined;
    const before = recent ?? shown;
    const moved = before !== undefined && before !== transition.state;
    known.current = { state: transition.state, at: now };

    void loadTransition()
      .then((module) => module.readTransition(client, { documentId, periodKey, sheetDefId, sheetCode, sheetCopyId }, transition, () => moved && handled.current === transition.revision))
      .then(
        (next) => {
          if (next !== null) setNotice(next);
        },
        // The part did not load: everything on the screen is read again, so the old state does not stay in silence.
        (error: unknown) => {
          claimPartFailure(error);
          void client.invalidateQueries();
        },
      );
  }, [client, documentId, periodKey, sheetDefId, sheetCode, sheetCopyId, transition]);

  return { notice, dismiss: useCallback(() => setNotice(null), []) };
}
