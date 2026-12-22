import { useCallback, useEffect, useRef, useState, type ComponentType, type JSX } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { isRefreshKey, isTypingOrDialogTarget } from '../shortcutKey';
import { SheetChangesPollMs } from './api';
import { sheetChainKey, startFirstPoll, type FirstPoll } from './firstPoll';
import { refreshSheetTables } from './refreshSheet';
import type { SheetLiveNoticesProps } from './SheetLiveNotices';
import './liveRefresh.css';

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

/** What the shell's refresh needs of the notices' marker chain (`useSheetChanges`). */
export interface LiveChain {
  readonly clear: () => void;
  readonly rebase: () => Promise<void>;
}

/**
 * LIVE-REFRESH B2/B3 (`.sync-local/plans/LIVE-REFRESH-PLAN.md`): data of other users on the open sheet.
 *
 * ⛔ No silent auto-reload under the user's hands: the poll only SAYS that the sheet changed; the refetch happens on
 * a click (banner or toolbar) or Shift+F5. Own edits never raise the banner (the server filters them).
 * ⚠ The shell (button, Shift+F5, the live region) is in the grid chunk and works at once; the poll and the notices are a lazy
 * chunk (`SheetLiveNotices`, the grid chunk is at its budget). The marker is asked here, when the sheet opens.
 */
export function useSheetLiveRefresh({ documentId, periodKey, tables }: SheetLiveRefreshProps): SheetLiveRefresh {
  const client = useQueryClient();
  const sheetDefId = tables[0]?.sheetDefId ?? null;
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  const [busy, setBusy] = useState(false);
  const inFlight = useRef(false);

  const tableIds = tables.map((table) => table.tableInstanceId);
  const idsRef = useRef(tableIds);
  idsRef.current = tableIds;

  const chain = useRef<LiveChain | null>(null);
  const first = useRef<FirstPoll | null>(null);
  const { Notices, load } = useNoticesChunk();

  const key = sheetChainKey(documentId, sheetDefId, periodKey, sheetCopyId);
  const askMarker = useCallback((): void => {
    first.current = key === null || sheetDefId === null ? null : startFirstPoll(key, documentId, sheetDefId, periodKey, sheetCopyId);
  }, [key, documentId, sheetDefId, periodKey, sheetCopyId]);
  useEffect(() => {
    // With the chunk there the chain asks for itself.
    if (chain.current === null && first.current?.key !== key) askMarker();
  }, [askMarker, key]);

  const run = useCallback(
    async (only: Iterable<number> | null): Promise<void> => {
      if (inFlight.current) return;
      inFlight.current = true;
      setBusy(true);
      try {
        if (only === null) {
          // The whole sheet: whatever the banner announced is read too.
          if (chain.current !== null) {
            await chain.current.rebase();
          } else {
            // ⛔ The notices chunk is not there yet (or failed): the refresh does not wait for it. The marker moves to "now" first,
            // as in `rebase`, and the chunk is asked for again.
            load();
            askMarker();
            await first.current?.answer.catch(() => undefined);
          }
          await refreshSheetTables(client, periodKey, idsRef.current);
        } else {
          chain.current?.clear();
          await refreshSheetTables(client, periodKey, only);
        }
      } finally {
        inFlight.current = false;
        setBusy(false);
      }
    },
    [client, periodKey, load, askMarker],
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
      <span>{t('liveRefresh.refresh')}</span>
    </button>
  );

  const banner = (
    <div className="ecr-live-host" role="status" aria-live="polite" aria-atomic="true" data-testid="sheet-live-host">
      {Notices !== null && (
        <Notices
          documentId={documentId}
          periodKey={periodKey}
          sheetDefId={sheetDefId}
          sheetCode={tables[0]?.sheetCode ?? null}
          sheetCopyId={sheetCopyId}
          first={first}
          busy={busy}
          onRefresh={(only) => void run(only)}
          chain={chain}
        />
      )}
    </div>
  );

  return { button, banner };
}

/**
 * The notices chunk, asked right after the first paint. A failed load is asked again on the poll's beat and on a refresh click: without
 * the chunk the sheet works, only foreign changes are not announced (not `lazy`: its error would take the sheet down).
 */
function useNoticesChunk(): { readonly Notices: ComponentType<SheetLiveNoticesProps> | null; readonly load: () => void } {
  const [Notices, setNotices] = useState<ComponentType<SheetLiveNoticesProps> | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const alive = useRef(false);
  const load = useCallback((): void => {
    if (timer.current !== null) clearTimeout(timer.current);
    timer.current = null;
    void import('./SheetLiveNotices').then(
      (module) => setNotices(() => module.default),
      () => {
        if (alive.current) timer.current ??= setTimeout(load, SheetChangesPollMs);
      },
    );
  }, []);
  useEffect(() => {
    alive.current = true;
    load();

    return () => {
      alive.current = false;
      if (timer.current !== null) clearTimeout(timer.current);
      timer.current = null;
    };
  }, [load]);

  return { Notices, load };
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
