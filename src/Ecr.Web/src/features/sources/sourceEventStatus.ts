import { t } from '@/shared/i18n';
import type { SourceEventLinkStatus } from './sourceEventsApi';

/**
 * States of the "source event ↔ document row" link (`ext.SourceEventLink.Status`, FEATURE-HSE301-VIEW §4.7.4) in
 * filter display order.
 *
 * ⚠ The same list as `SourceEventLinkStatus` in `schema.d.ts`: the `satisfies` below will not let a new
 * state be skipped silently: the compiler will require it both here and in both `switch`es.
 */
export const SourceEventStatuses = [
  'Synced',
  'Open',
  'Missing',
  'PeriodClosed',
  'PeriodChanged',
  'PeriodNotOpen',
  'Unmapped',
  'RowLimit',
] as const satisfies readonly SourceEventLinkStatus[];

/**
 * State name in the interface language.
 *
 * ⛔ Every branch is a key LITERAL, not `t(\`sourceEvents.status.${status}\`)`: the guard
 * `Кожен_рядок_якого_просить_клієнт_є_в_каталозі` sees only literals, and a key built from a template would pass
 * by it without a row in the seed.
 */
export function statusLabel(status: SourceEventLinkStatus): string {
  switch (status) {
    case 'Synced':
      return t('sourceEvents.status.Synced');
    case 'Open':
      return t('sourceEvents.status.Open');
    case 'Missing':
      return t('sourceEvents.status.Missing');
    case 'PeriodClosed':
      return t('sourceEvents.status.PeriodClosed');
    case 'PeriodChanged':
      return t('sourceEvents.status.PeriodChanged');
    case 'PeriodNotOpen':
      return t('sourceEvents.status.PeriodNotOpen');
    case 'Unmapped':
      return t('sourceEvents.status.Unmapped');
    case 'RowLimit':
      return t('sourceEvents.status.RowLimit');
  }
}

/** What the state means for the document row and what to do about it (badge hint). */
export function statusExplanation(status: SourceEventLinkStatus): string {
  switch (status) {
    case 'Synced':
      return t('sourceEvents.statusHint.Synced');
    case 'Open':
      return t('sourceEvents.statusHint.Open');
    case 'Missing':
      return t('sourceEvents.statusHint.Missing');
    case 'PeriodClosed':
      return t('sourceEvents.statusHint.PeriodClosed');
    case 'PeriodChanged':
      return t('sourceEvents.statusHint.PeriodChanged');
    case 'PeriodNotOpen':
      return t('sourceEvents.statusHint.PeriodNotOpen');
    case 'Unmapped':
      return t('sourceEvents.statusHint.Unmapped');
    case 'RowLimit':
      return t('sourceEvents.statusHint.RowLimit');
  }
}

/**
 * Badge color: theme tokens only (`W4.2`) and neutral gray.
 *
 * ⚠ `Missing`, `PeriodChanged`, `Unmapped` need the person's attention (the row remained but diverged from PI); `RowLimit`:
 * the event was not written at all; `Open`, `PeriodNotOpen`, `PeriodClosed` are an expected state that asks for no action.
 */
export function statusColor(status: SourceEventLinkStatus): string {
  switch (status) {
    case 'Synced':
      return 'statusSuccess';
    case 'Missing':
    case 'PeriodChanged':
    case 'Unmapped':
      return 'statusWarning';
    case 'RowLimit':
      return 'statusError';
    case 'Open':
    case 'PeriodNotOpen':
    case 'PeriodClosed':
      return 'gray';
  }
}
