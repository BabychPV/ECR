import { lazy, Suspense, useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary, DocumentTableDto } from '@/api/types';
import { sheetStateKey } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { isEventOfSheet, workflowHistoryQuery } from '@/features/workflow/api';
import { refreshSheetWorkflow } from '@/features/workflow/refreshSheetWorkflow';
import { whileStatusStale } from '@/features/workflow/statusStale';
import { t } from '@/shared/i18n';
import { isRefreshKey, isTypingOrDialogTarget } from '../shortcutKey';
import { sinceSubmissionKey } from '../sinceSubmissionKey';
import { SheetChangesPollMs } from './api';
import { refreshSheetTables } from './refreshSheet';
import type { StatusNotice } from './SheetLiveBanners';
import { useSheetChanges, type StatusChange } from './useSheetChanges';
import './liveRefresh.css';

// Grid chunk budget (185 KB gzip): the banners appear only after a poll found another user's change; the live region stays.
const SheetLiveBanners = lazy(() => import('./SheetLiveBanners'));

export interface SheetLiveRefreshProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Tables of the active sheet the user sees (`GET …/documents/{id}/tables`, one sheet). */
  readonly tables: readonly DocumentTableDto[];
}

export interface SheetLiveRefresh {
  /** Toolbar "Refresh" (Shift+F5): re-read every table of the sheet, keeping the user's edits. */
  readonly button: JSX.Element;
  /** Polite live region with "Updated by <user> at HH:MM — Refresh" when somebody else changed the sheet. */
  readonly banner: JSX.Element;
}

/**
 * LIVE-REFRESH B2/B3 (`.sync-local/plans/LIVE-REFRESH-PLAN.md`): data of other users on the open sheet.
 *
 * ⛔ No silent auto-reload under the user's hands: the poll only SAYS that the sheet changed; the refetch happens on
 * a click (banner or toolbar) or Shift+F5. Own edits never raise the banner (the server filters them).
 * ⚠ Lives in the grid chunk (`SheetWorkspace`), so the route budget (`D-132`) does not grow.
 */
export function useSheetLiveRefresh({ documentId, periodKey, tables }: SheetLiveRefreshProps): SheetLiveRefresh {
  const client = useQueryClient();
  const sheetDefId = tables[0]?.sheetDefId ?? null;
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  const changes = useSheetChanges(documentId, sheetDefId, periodKey, sheetCopyId);
  const [busy, setBusy] = useState(false);
  const inFlight = useRef(false);

  const tableIds = tables.map((table) => table.tableInstanceId);
  const idsRef = useRef(tableIds);
  idsRef.current = tableIds;
  const changesRef = useRef(changes);
  changesRef.current = changes;

  const run = useCallback(
    async (only: Iterable<number> | null): Promise<void> => {
      if (inFlight.current) return;
      inFlight.current = true;
      setBusy(true);
      try {
        if (only === null) {
          // The whole sheet: whatever the banner announced is read too.
          await changesRef.current.rebase();
          await refreshSheetTables(client, periodKey, idsRef.current);
        } else {
          changesRef.current.clear();
          await refreshSheetTables(client, periodKey, only);
        }
        // The numbers are new, so are the frames of those that aren't the submitted ones (a sheet that isn't submitted has no such query).
        if (sheetDefId !== null) void client.invalidateQueries({ queryKey: sinceSubmissionKey(documentId, periodKey, sheetDefId, sheetCopyId) });
      } finally {
        inFlight.current = false;
        setBusy(false);
      }
    },
    [client, documentId, periodKey, sheetDefId, sheetCopyId],
  );

  // Shift+F5 — the same action as the button; not from an input, a cell editor or a dialog.
  const runRef = useRef(run);
  runRef.current = run;
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (!isRefreshKey(event) || isTypingOrDialogTarget(event.target)) return;
      event.preventDefault();
      void runRef.current(null);
    };

    window.addEventListener('keydown', onKey);

    return () => window.removeEventListener('keydown', onKey);
  }, []);

  const label = t('liveRefresh.refresh');
  const button = (
    <button
      type="button"
      className="ecr-full-btn ecr-live-refresh-btn"
      title={t('liveRefresh.refreshTitle')}
      aria-keyshortcuts="Shift+F5"
      aria-busy={busy}
      onClick={() => void run(null)}
      data-testid="sheet-refresh"
    >
      <RefreshGlyph spinning={busy} />
      <span>{label}</span>
    </button>
  );

  const status = useStatusTransition(
    documentId,
    periodKey,
    sheetDefId,
    tables[0]?.sheetCode ?? null,
    sheetCopyId,
    changes.statusChange,
  );

  const change = changes.change;
  const banner = (
    <div className="ecr-live-host" role="status" aria-live="polite" aria-atomic="true" data-testid="sheet-live-host">
      {(status.notice !== null || change !== null) && (
        <Suspense fallback={null}>
          <SheetLiveBanners
            sheetDefId={sheetDefId}
            notice={status.notice}
            onDismiss={status.dismiss}
            change={change}
            busy={busy}
            onRefresh={() => void run(change?.tables.keys() ?? null)}
          />
        </Suspense>
      )}
    </div>
  );

  return { button, banner };
}

/** ✎ fx-livestatus-409: how long the state of the previous transition counts as "what the user was last told". */
const FollowUpWindowMs = 2 * SheetChangesPollMs;

/**
 * ✎ LIVE-STATUS: a transition of the sheet seen by the poll → re-read everything that depends on the state
 * (`refreshSheetWorkflow` — the same keys as own workflow actions) while the action bar is held disabled
 * (`whileStatusStale`), then a polite notice — only when the state on the screen really moved (own action in this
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

    void whileStatusStale(documentId, periodKey, () =>
      refreshSheetWorkflow(client, documentId, { sheetDefId, periodKey }),
    ).then(async () => {
      if (!moved || handled.current !== transition.revision) return;

      let by: string | null = null;
      try {
        const events = await client.fetchQuery({ ...workflowHistoryQuery(documentId, periodKey, sheetCopyId), staleTime: 5_000 });
        const latest = Array.isArray(events) && sheetCode !== null
          ? events.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId) && event.toState === transition.state)
          : undefined;
        by = latest?.byDisplayName ?? null;
      } catch {
        // The author is an accessory: without the log the notice says "another user".
      }
      if (handled.current === transition.revision) setNotice({ state: transition.state, by });
    });
  }, [client, documentId, periodKey, sheetDefId, sheetCode, sheetCopyId, transition]);

  return { notice, dismiss: useCallback(() => setNotice(null), []) };
}

/** Two arrows in a circle; decorative — the button has its text. */
function RefreshGlyph({ spinning }: { readonly spinning: boolean }): JSX.Element {
  return (
    <svg
      width={14}
      height={14}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
      data-spin={spinning ? '' : undefined}
    >
      <path d="M20 11a8 8 0 0 0-14.3-4.9L4 8M4 4v4h4M4 13a8 8 0 0 0 14.3 4.9L20 16M20 20v-4h-4" />
    </svg>
  );
}
