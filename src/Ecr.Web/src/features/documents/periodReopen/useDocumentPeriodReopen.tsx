import { Suspense, useEffect, useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { getDocumentPeriodReopen, periodReopenKey } from './api';
import { DialogNotLoaded, InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

type PeriodState = components['schemas']['PeriodState'];

/** Dialog — as a separate chunk (`D-132`): the date-and-time field is needed only by whoever opens a month. */
const ReopenedDocumentChip = lazyPart(async () => ({ default: (await import('./ReopenedDocumentChip')).ReopenedDocumentChip }), InlineNotLoaded);

const loadDialog = () => import('./DocumentPeriodReopenDialog');
const DocumentPeriodReopenDialog = lazyPart(async () => ({ default: (await loadDialog()).DocumentPeriodReopenDialog }), DialogNotLoaded);

/** Longest `setTimeout` pause (2^31 − 1 ms): a longer deadline is checked again after it. */
const MaxTimerMs = 2_147_483_647;

/**
 * PERF-16: random 0..30 s added to the expiry timer. ⛔ Without it every viewer of a period whose reopen window ends
 * (the same wall-clock moment for all of them) refetches `slices.all()` in the same second. The server enforces the
 * lock regardless; the spread only delays the screen catching up.
 */
export const ReopenExpirySpreadMs = 30_000;

/** Delay of the expiry refresh for a window that ends in `left` ms; `random` is injectable for tests. */
export function reopenExpiryDelayMs(left: number, random: () => number = Math.random): number {
  const spread = Math.floor(Math.min(Math.max(random(), 0), 0.999_999) * ReopenExpirySpreadMs);

  return Math.min(Math.max(left, 0) + 1_000 + spread, MaxTimerMs);
}

interface DocumentPeriodReopenArgs {
  readonly documentId: number;
  readonly periodKey: number;
  /** `PeriodKind` of a document whose periods are not months. */
  readonly periodKind?: string | null | undefined;
  /** Month state from the project calendar (the same for all documents). */
  readonly periodState: PeriodState | undefined;
  /**
   * Site time zone (IANA) from the project calendar: the deadline in the banner is in it, as in the month row "Projects → Periods"
   * (p3-1110: the browser zone stood here, and the same deadline read "Nov 10, 9:00 PM" versus "Nov 11, 12:00 AM").
   * Until the calendar arrives — the browser zone.
   */
  readonly timeZoneId?: string | null | undefined;
}

interface DocumentPeriodReopen {
  /** Month state FOR THIS document: an active exception makes a closed month `Grace` (as the server does). */
  readonly periodState: PeriodState | undefined;
  /** Action in the closed period banner: a button or a disabled button with the reason in words; `null` — no action. */
  readonly lockAction: JSX.Element | null;
  /** "Reopened for this document until …" — while the exception is in force. */
  readonly banner: JSX.Element | null;
  /** Dialog — outside the banner: the banner disappears as soon as the month is opened. */
  readonly dialog: JSX.Element | null;
}

/**
 * Acceptance 08.11 (i): a closed month opened only for THIS document (human's word 08.11: "what if I need to
 * open it for just one document?").
 *
 * ⚠ The request — only when the month is closed: in an open one the exception changes nothing. The right and the reason for refusal are decided by
 * the server (`Period.Reopen` in the document project), the client only shows them. The other documents of the month stay closed.
 *
 * ⛔ The deadline acts by itself: as soon as `openUntil` passes, the page re-reads the state, the document and the slices — the grid is locked again without
 * a reload.
 */
export function useDocumentPeriodReopen({ documentId, periodKey, periodKind, periodState, timeZoneId }: DocumentPeriodReopenArgs): DocumentPeriodReopen {
  const closed = periodState === 'Closed';
  const queryClient = useQueryClient();
  const [opened, setOpened] = useState(false);

  const query = useQuery({
    queryKey: periodReopenKey(documentId, periodKey),
    queryFn: () => getDocumentPeriodReopen(documentId, periodKey),
    enabled: closed,
  });

  const state = closed ? query.data : undefined;
  const active = state?.active ?? null;
  const openUntil = active?.openUntil ?? null;

  useEffect(() => {
    if (openUntil === null) return undefined;

    const left = Date.parse(openUntil) - Date.now();
    const timer = setTimeout(() => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.document.ofDocument(documentId) });
      void queryClient.invalidateQueries({ queryKey: queryKeys.slices.all() });
    }, reopenExpiryDelayMs(left));

    return () => clearTimeout(timer);
  }, [openUntil, documentId, queryClient]);

  const period = periodNameOf(periodKey, periodKind);

  let lockAction: JSX.Element | null = null;
  if (closed && query.isPending) {
    // Keep the action's place while its state loads: a late button shifted the sheet panel below it.
    lockAction = (
      <Button size="xs" variant="light" loading disabled data-testid="document-period-reopen-pending" aria-hidden="true" tabIndex={-1}>
        {t('document.reopen.action', { period })}
      </Button>
    );
  } else if (state !== undefined && active === null) {
    if (state.canOpen) {
      lockAction = (
        <Button size="xs" variant="light" onClick={() => setOpened(true)} data-testid="document-period-reopen">
          {t('document.reopen.action', { period })}
        </Button>
      );
    } else if (state.denial === 'NoPermission') {
      // i6: the action is visible but unavailable — and the reason in words next to it, not only in a hint.
      lockAction = (
        <Group gap="xs" wrap="wrap">
          <Button size="xs" variant="light" disabled data-testid="document-period-reopen">
            {t('document.reopen.action', { period })}
          </Button>
          <Text size="sm" data-testid="document-period-reopen-denied">
            {t('document.reopen.noPermission')}
          </Text>
        </Group>
      );
    }
  }

  // ✎ DOCUX L8 (no. 9): "opened for the document until …" — a CHIP in the status row. ✎ b27 route-budget: the chip code is a lazy chunk.
  const banner =
    active === null ? null : (
      <Suspense fallback={null}>
        <ReopenedDocumentChip
          period={period}
          openUntil={active.openUntil}
          reason={active.reason}
          openedBy={active.openedByName ?? String(active.openedByUserId)}
          timeZoneId={timeZoneId}
        />
      </Suspense>
    );

  const dialog =
    opened && state !== undefined ? (
      <Suspense fallback={null}>
        <DocumentPeriodReopenDialog
          documentId={documentId}
          periodKey={periodKey}
          defaultOpenUntil={state.defaultOpenUntil}
          timeZoneId={timeZoneId}
          onClose={() => setOpened(false)}
        />
      </Suspense>
    ) : null;

  return {
    periodState: active !== null && periodState === 'Closed' ? 'Grace' : periodState,
    lockAction,
    banner,
    dialog,
  };
}
