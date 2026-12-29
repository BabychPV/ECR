import type { JSX } from 'react';
import { Alert, Group } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { DocumentLock } from './documentLock';
import { usePeriodName, type PeriodName } from './documentPeriod';
import { yearLabel } from './yearLayout';

/** Banner properties. */
interface DocumentLockBannerProps {
  readonly lock: DocumentLock | null;
  /** The period — in the text, so that the banner says WHICH exactly is closed. */
  readonly periodKey: number;
  /**
   * Acceptance 08.11 (i1): closed-period action — «Reopen … for this document…» (or a disabled button with a reason).
   * Shown only under the reason `periodClosed`.
   */
  readonly periodAction?: JSX.Element | null;
  /**
   * ✎ LAND-YEAR L7a (plan item 17): a «year» document — the period in the text is «Year YYYY», not the anchor month name: the lock of such
   * a document is the yearly aggregate of months (`yearAggregatePeriodState`), and «January 2026 is locked» would name the wrong thing.
   */
  readonly yearLayout?: boolean;
}

/**
 * Banner «why nothing can be changed here» above the document grids (`F-18`).
 *
 * ⚠ The text of a submitted sheet is exactly the one promised by the user
 * guide (section 5.3, `grid.submittedReadOnlyHint`): a person who looks for it by the
 * guide must find the same sentence.
 *
 * ⚠ `role="status"`, not `alert`: this is a document state, not a
 * just-happened error — the reader should say it, but not interrupt.
 */
export function DocumentLockBanner({
  lock,
  periodKey,
  periodAction = null,
  yearLayout = false,
}: DocumentLockBannerProps): JSX.Element | null {
  const nameOf = usePeriodName();
  if (lock === null) return null;

  return (
    <Alert color="statusWarning" variant="light" role="status" data-document-lock={lock}>
      {textOf(lock, periodKey, yearLayout, nameOf)}
      {lock === 'periodClosed' && periodAction !== null && <Group mt="xs">{periodAction}</Group>}
    </Alert>
  );
}

function textOf(lock: DocumentLock, periodKey: number, yearLayout: boolean, nameOf: PeriodName): string {
  // ✎ UAT 08.11 (F13-p209 P2-1): the period — by name («January 2026»), not by the raw key 202601.
  // ✎ LAND-YEAR L7a: a «year» document — «Year 2026».
  const period = yearLayout ? yearLabel(periodKey) : nameOf(periodKey);

  switch (lock) {
    case 'projectArchived':
      return t('document.lock.projectArchived');
    case 'periodClosed':
      return t('document.lock.periodClosed', { period });
    case 'periodNotOpen':
      return t('document.lock.periodNotOpen', { period });
    case 'sheetSubmitted':
      return t('grid.submittedReadOnlyHint');
    case 'periodClosedAdmin':
      return t('document.lock.periodClosedAdmin', { period });
    case 'sheetApproved':
      return t('document.lock.sheetApproved');
  }
}
