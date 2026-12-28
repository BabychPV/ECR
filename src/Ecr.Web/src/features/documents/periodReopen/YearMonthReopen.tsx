import { Suspense, useState, type JSX } from 'react';
import { Button, Menu, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { usePeriodName } from '../documentPeriod';
import { getDocumentPeriodReopen, periodReopenKey } from './api';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

type PeriodState = components['schemas']['PeriodState'];

/** The same dialog as for a monthly document (a separate chunk, `D-132`). */
const loadDialog = () => import('./DocumentPeriodReopenDialog');
const DocumentPeriodReopenDialog = lazyPart(async () => ({ default: (await loadDialog()).DocumentPeriodReopenDialog }), DialogNotLoaded);

export interface YearMonthReopenProps {
  readonly documentId: number;
  /** Months of the document year from the project calendar (only this year, ascending). */
  readonly months: readonly { readonly periodKey: number; readonly state?: PeriodState | null | undefined }[];
  readonly timeZoneId?: string | null | undefined;
  /**
   * ✎ b14 doc-notices-compact: months already reopened for the document (card's reopenedPeriods) — the item is unavailable: the
   * chip in the header says so, and a «Reopened for this document until …» line next to the button duplicated it.
   */
  readonly reopened?: readonly number[] | undefined;
}

/**
 * ✎ LAND-YEAR L7a (coordinator's decision 17.11): a «year» document reopens a closed MONTH for itself from the document itself.
 *
 * L7a leads any month `?periodKey` to the year anchor, so «Reopen <month> for this document…» from the closed-period
 * banner (`useDocumentPeriodReopen`) remained only for the anchor. Here — a choice of a month of the year: the same API
 * (`GET/POST …/period-reopen`), the same right (`Period.Reopen`, decided by the server: `canOpen`/`denial`) and the same reason
 * and term dialog; it differs from the monthly path only in the target — a month from the choice, not from the address.
 *
 * ⚠ Only a closed month can be reopened: other items are unavailable. The page shows the button only with the `Period.Reopen` right
 * and only when the year has a closed month.
 */
export function YearMonthReopen({ documentId, months, timeZoneId, reopened = [] }: YearMonthReopenProps): JSX.Element {
  const periodName = usePeriodName();
  const [target, setTarget] = useState<number | null>(null);
  const [dialogOpen, setDialogOpen] = useState(false);

  const query = useQuery({
    queryKey: periodReopenKey(documentId, target ?? 0),
    queryFn: () => getDocumentPeriodReopen(documentId, target ?? 0),
    enabled: target !== null,
  });
  const state = target === null ? undefined : query.data;

  // The response arrived: allowed — the dialog; already open or denied — in words next to it (no dialog).
  const showDialog = dialogOpen && target !== null && state !== undefined && state.canOpen && state.active === null;

  return (
    <>
      <Menu position="bottom-end" withinPortal>
        <Menu.Target>
          <Button size="xs" variant="default" data-testid="year-month-reopen">
            {t('document.reopen.chooseMonth')}
          </Button>
        </Menu.Target>
        <Menu.Dropdown>
          {months.map((month) => (
            <Menu.Item
              key={month.periodKey}
              disabled={month.state !== 'Closed' || reopened.includes(month.periodKey)}
              data-year-reopen-month={month.periodKey}
              onClick={() => {
                setTarget(month.periodKey);
                setDialogOpen(true);
              }}
            >
              {periodName(month.periodKey)}
            </Menu.Item>
          ))}
        </Menu.Dropdown>
      </Menu>

      {/* ✎ b14 doc-notices-compact: we no longer write «open until …» here — the chip in the header says so (ReopenedMonthsChip). */}

      {target !== null && state !== undefined && state.active === null && !state.canOpen && state.denial === 'NoPermission' && (
        <Text size="sm" data-testid="year-month-reopen-denied">
          {t('document.reopen.noPermission')}
        </Text>
      )}

      {showDialog && target !== null && state !== undefined && (
        <Suspense fallback={null}>
          <DocumentPeriodReopenDialog
            documentId={documentId}
            periodKey={target}
            defaultOpenUntil={state.defaultOpenUntil}
            timeZoneId={timeZoneId}
            onClose={() => setDialogOpen(false)}
          />
        </Suspense>
      )}
    </>
  );
}
