import { t } from '@/shared/i18n';

/**
 * ✎ doc-header-redesign: the summary "Submitted: January–June · Draft: …" in the state row was replaced by the header's month strip
 * (`header/DocumentHeadParts.tsx`, state — by colour and word in `aria-label`); the type and the state word remain here.
 */

/** State of one month of the yearly sheet (`submission-target.monthColumns`, merged by months). */
export interface MonthStatus {
  readonly periodKey: number;
  readonly status: string;
}

/** State word (`status.sheet.*`, literal keys for the catalog guard); unknown state — as is. */
export function stateWord(state: string): string {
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
