import { useCallback, useEffect, useRef, useState, type JSX, type RefObject } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary } from '@/api/types';
import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { sheetStateKey } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { isEventOfSheet, workflowHistoryQuery } from '@/features/workflow/api';
import { refreshSheetWorkflow } from '@/features/workflow/refreshSheetWorkflow';
import { whileStatusStale } from '@/features/workflow/statusStale';
import { formatTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { SheetChangesPollMs } from './api';
import type { FirstPoll } from './firstPoll';
import type { LiveChain } from './SheetLiveRefresh';
import { useSheetChanges, type ForeignChange, type StatusChange } from './useSheetChanges';
import './liveNotices.css';

export interface SheetLiveNoticesProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetDefId: number | null;
  readonly sheetCode: string | null;
  readonly sheetCopyId: number | null;
  /** The marker request sent when the sheet opened, before this chunk came (`firstPoll.ts`). */
  readonly first: RefObject<FirstPoll | null>;
  readonly busy: boolean;
  /** The refresh of the shell (one at a time): the tables the banner announced. */
  readonly onRefresh: (tableInstanceIds: Iterable<number>) => void;
  /** Published while mounted: the shell's own refresh moves this marker chain. */
  readonly chain: RefObject<LiveChain | null>;
}

/**
 * The notices of `useSheetLiveRefresh` ("Updated by …", "Status changed …") and the 30 s poll behind them - a lazy chunk (the grid
 * chunk is at its budget). The live region, the button and Shift+F5 stay in the shell. ⛔ Nothing is lost while the chunk loads: the
 * chain starts from the marker the shell asked for when the sheet opened, so a change made meanwhile answers the next beat.
 */
export default function SheetLiveNotices({
  documentId, periodKey, sheetDefId, sheetCode, sheetCopyId, first, busy, onRefresh, chain,
}: SheetLiveNoticesProps): JSX.Element {
  const changes = useSheetChanges(documentId, sheetDefId, periodKey, sheetCopyId, first);
  const { clear, rebase } = changes;
  useEffect(() => {
    const own = { clear, rebase };
    chain.current = own;
    return () => {
      if (chain.current === own) chain.current = null;
    };
  }, [chain, clear, rebase]);

  const label = t('liveRefresh.refresh');
  const status = useStatusTransition(documentId, periodKey, sheetDefId, sheetCode, sheetCopyId, changes.statusChange);
  const change = changes.change;

  return (
    <>
      {/* ✎ DOCUX L7: a foreign state transition and a foreign change go in the page message line, not as banners. Priority 5 (above
          calculation problems): the data on screen is stale, and the person must see this before the next edit (RC b18).
          ✎ e2e-stand RC b18 (liveStatus): a foreign STATE TRANSITION has priority 4, above "Updated by …" (5). Edit A, noticed by
          the previous poll, was published earlier with the same priority 5, and "Status changed by A: Submitted" hid behind
          "+1 more": B did not see that the sheet was now read-only and waiting for their decision. */}
      {status.notice !== null && (
        <NoticeSlot
          id={`live-status:${String(sheetDefId)}`}
          priority={4}
          tone="info"
          text={statusBannerText(status.notice)}
          onDismiss={status.dismiss}
          testId="notice-live-status"
          data={{ 'data-live-status': status.notice.state }}
        >
        <div className="ecr-live-banner" data-testid="sheet-status-banner" data-live-status={status.notice.state}>
          <span className="ecr-live-banner-text">{statusBannerText(status.notice)}</span>
          <button
            type="button"
            className="ecr-full-btn ecr-live-refresh-btn"
            onClick={status.dismiss}
            data-testid="sheet-status-dismiss"
          >
            {t('common.close')}
          </button>
        </div>
        </NoticeSlot>
      )}
      {change !== null && (
        <NoticeSlot
          id={`live-change:${String(sheetDefId)}`}
          priority={5}
          data={{ 'data-live-tables': [...change.tables.keys()].join(',') }}
          tone="info"
          text={bannerText(change)}
          actions={[{ label, run: () => onRefresh(change.tables.keys()), keys: 'Shift+F5', testId: 'notice-live-refresh' }]}
          testId="notice-live-change"
        >
        <div className="ecr-live-banner" data-testid="sheet-live-banner" data-live-tables={[...change.tables.keys()].join(',')}>
          <span className="ecr-live-banner-text">{bannerText(change)}</span>
          <button
            type="button"
            className="ecr-full-btn ecr-live-refresh-btn"
            aria-busy={busy}
            onClick={() => onRefresh(change.tables.keys())}
            data-testid="sheet-live-refresh"
          >
            {label}
          </button>
        </div>
        </NoticeSlot>
      )}
    </>
  );
}

/** "Updated by <user> at HH:MM"; unknown author or time — the generic text (never a made-up name). */
export function bannerText(change: ForeignChange): string {
  const time = change.at === null ? '' : formatTime(change.at);

  if (time === '') return t('liveRefresh.updatedNoTime');
  if (change.by === null || change.by.trim() === '') return t('liveRefresh.updatedByOther', { time });

  return t('liveRefresh.updatedBy', { user: change.by, time });
}

/** ✎ LIVE-STATUS: what the "Status changed" banner says. */
export interface StatusNotice {
  readonly state: string;
  /** Author of the transition from the transition log; `null` — unknown (never a made-up name). */
  readonly by: string | null;
}

/** "Status changed by <user>: Submitted"; unknown author — "by another user". */
export function statusBannerText(notice: StatusNotice): string {
  const status = sheetStateLabel(notice.state);
  if (notice.by === null || notice.by.trim() === '') return t('liveStatus.changedByOther', { status });

  return t('liveStatus.changedBy', { user: notice.by, status });
}

/** Label of a sheet state (`status.sheet.*`, literal keys for the catalog guard); an unknown state — as is. */
function sheetStateLabel(state: string): string {
  switch (state) {
    case 'Draft':
      return t('status.sheet.Draft');
    case 'Submitted':
      return t('status.sheet.Submitted');
    case 'Approved':
      return t('status.sheet.Approved');
    case 'Rejected':
      return t('status.sheet.Rejected');
    default:
      return state;
  }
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
