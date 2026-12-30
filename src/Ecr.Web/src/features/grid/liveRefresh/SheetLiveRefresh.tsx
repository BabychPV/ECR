import { Suspense, useCallback, useEffect, useRef, useState, type JSX, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { useQueryClient } from '@tanstack/react-query';
import type { PageTable } from '@/features/documents/tablesByMonth';
import { acknowledgeApprovalRevision, forgetApprovalRevision } from '@/features/workflow/approvalRevision';
import { t } from '@/shared/i18n';
import { PanelNotLoaded, lazyPart, type NotLoadedProps } from '@/shared/ui/lazyPart';
import { isRefreshKey, isTypingOrDialogTarget } from '../shortcutKey';
import { pollSheetChanges } from './api';
import { chainKey, eventMonthOf, type LiveLink } from './liveLink';
import type { SheetLivePartProps } from './SheetLivePart';
import './liveRefresh.css';

// Grid chunk budget (185 KB gzip): the poll and the re-read come by themselves; nothing is missed while they load (`useFirstAnswer`).
const SheetLivePart = lazyPart(() => import('./SheetLivePart'), LiveNotLoaded);

export interface SheetLiveRefreshProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Tables of the active sheet the user sees (`GET …/documents/{id}/tables`, one sheet). */
  readonly tables: readonly PageTable[];
}

export interface SheetLiveRefresh {
  /** Toolbar "Refresh" (Shift+F5): re-read every table of the sheet, keeping the user's edits. */
  readonly button: JSX.Element;
  /** Polite live region with "Updated by <user> at HH:MM — Refresh" when somebody else changed the sheet. */
  readonly banner: JSX.Element;
  /** The poll. Draws nothing in its own place; ⛔ that place must stay the same in every layout of the page (`SheetLivePart`). */
  readonly part: JSX.Element;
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
  const eventMonth = eventMonthOf(tables, periodKey);
  const [busy, setBusy] = useState(false);
  const [host, setHost] = useState<HTMLElement | null>(null);
  const link = useRef<LiveLink>({ run: null, wanted: false, failed: false, first: new Map() });
  useFirstAnswer(link, documentId, sheetDefId, periodKey, sheetCopyId);
  useFirstAnswer(link, documentId, eventMonth === null ? null : sheetDefId, eventMonth ?? periodKey, sheetCopyId);

  const refresh = useCallback((): void => {
    const own = link.current;
    if (own.run !== null) void own.run(null);
    // Without the chunk there is no telling what belongs to the sheet: everything on the screen is read again.
    else if (own.failed) void client.invalidateQueries();
    else {
      own.wanted = true;
      setBusy(true);
    }
  }, [client]);
  const onFailed = useCallback((): void => {
    const own = link.current;
    own.failed = true;
    if (!own.wanted) return;
    own.wanted = false;
    setBusy(false);
    void client.invalidateQueries();
  }, [client]);

  // Shift+F5 — the same action as the button; not from an input, a cell editor or a dialog.
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (!isRefreshKey(event) || isTypingOrDialogTarget(event.target)) return;
      event.preventDefault();
      refresh();
    };

    window.addEventListener('keydown', onKey);

    return () => window.removeEventListener('keydown', onKey);
  }, [refresh]);

  const label = t('liveRefresh.refresh');
  const button = (
    <button
      type="button"
      className="ecr-full-btn ecr-live-refresh-btn"
      title={t('liveRefresh.refreshTitle')}
      aria-keyshortcuts="Shift+F5"
      aria-busy={busy}
      onClick={refresh}
      data-testid="sheet-refresh"
    >
      <RefreshGlyph spinning={busy} />
      <span>{label}</span>
    </button>
  );

  const banner = (
    <div ref={setHost} className="ecr-live-host" role="status" aria-live="polite" aria-atomic="true" data-testid="sheet-live-host" />
  );
  const part = (
    <Suspense fallback={null}>
      <SheetLivePart
        documentId={documentId}
        periodKey={periodKey}
        tables={tables}
        link={link}
        host={host}
        busy={busy}
        onBusy={setBusy}
        onFailed={onFailed}
      />
    </Suspense>
  );

  return { button, banner, part };
}

/**
 * The first answer of a marker chain says from when on a change is "since". Asked for with the sheet, not with the chunk: a change made while the chunk
 * was loading would be older than the marker, and nobody would hear of it. Once the chunk is here, it asks by itself.
 */
function useFirstAnswer(
  link: RefObject<LiveLink>,
  documentId: number,
  sheetDefId: number | null,
  periodKey: number,
  sheetCopyId: number | null,
): void {
  useEffect(() => {
    const own = link.current;
    // ⚠ The effects of the chunk run before this one: if it is here, it has asked already.
    if (sheetDefId === null || own.run !== null) return undefined;

    const key = chainKey(documentId, sheetDefId, periodKey, sheetCopyId);
    const answer = pollSheetChanges(documentId, sheetDefId, periodKey, null, null, sheetCopyId);
    own.first.set(key, answer);
    // Audit BL-1: what the approver saw is known without the chunk too. A failure is for the chain, which asks again.
    answer
      .then((fresh) => {
        const revision: unknown = fresh?.body.statusRevision;
        if (own.first.get(key) === answer && own.run === null && typeof revision === 'string') {
          acknowledgeApprovalRevision(documentId, sheetDefId, periodKey, sheetCopyId, revision);
        }
      })
      .catch(() => undefined);

    return () => {
      own.first.delete(key);
      forgetApprovalRevision(documentId, sheetDefId, periodKey, sheetCopyId);
    };
  }, [link, documentId, sheetDefId, periodKey, sheetCopyId]);
}

/** The chunk did not come: said in the live region, with "Try again". */
function LiveNotLoaded({ onRetry, part }: NotLoadedProps<SheetLivePartProps>): JSX.Element | null {
  const { onFailed, host } = part;
  useEffect(() => onFailed(), [onFailed]);

  return host === null ? null : createPortal(<PanelNotLoaded onRetry={onRetry} />, host);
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
