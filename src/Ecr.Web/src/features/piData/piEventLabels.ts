import { t } from '@/shared/i18n';

/*
 * Labels of the «PI says / in the cell» comparison and reasons (`D-465`, server `PiValueComparison` / `PiValueReason`).
 *
 * ⛔ Each branch is a KEY LITERAL: the catalog guard sees only literals, a key from a template would slip past it.
 */

/** Comparison in the interface language; unknown — as is. */
export function comparisonLabel(comparison: string): string {
  switch (comparison) {
    case 'Match':
      return t('piEvents.compareMatch');
    case 'ManualEdit':
      return t('piEvents.compareManualEdit');
    case 'NotWritten':
      return t('piEvents.compareNotWritten');
    case 'NotUpdated':
      return t('piEvents.compareNotUpdated');
    case 'NoSourceValue':
      return t('piEvents.compareNoSourceValue');
    case 'NotComparable':
      return t('piEvents.compareNotComparable');
    case 'Hidden':
      return t('piEvents.compareHidden');
    default:
      return comparison;
  }
}

/** Comparison badge colour (semantic theme colours — both themes). */
export function comparisonColor(comparison: string): string {
  switch (comparison) {
    case 'Match':
      return 'statusSuccess';
    case 'ManualEdit':
    case 'NotUpdated':
    case 'NotWritten':
      return 'statusWarning';
    default:
      return 'gray';
  }
}

/** Reason in the interface language; unknown — as is. */
export function reasonLabel(reason: string): string {
  switch (reason) {
    case 'Open':
      return t('piEvents.reasonOpen');
    case 'PeriodClosed':
      return t('piEvents.reasonPeriodClosed');
    case 'PeriodNotOpen':
      return t('piEvents.reasonPeriodNotOpen');
    case 'SheetLocked':
      return t('piEvents.reasonSheetLocked');
    case 'RowLimit':
      return t('piEvents.reasonRowLimit');
    case 'Unmapped':
      return t('piEvents.reasonUnmapped');
    case 'PeriodChanged':
      return t('piEvents.reasonPeriodChanged');
    case 'OpenAtPeriodClose':
      return t('piEvents.reasonOpenAtPeriodClose');
    case 'KeptManual':
      return t('piEvents.reasonKeptManual');
    case 'Missing':
      return t('piEvents.reasonMissing');
    case 'Pending':
      return t('piEvents.reasonPending');
    default:
      return reason;
  }
}
