import { t } from '@/shared/i18n';
import type { AfterFormulas } from './calcStatusModel';

/** What goes on after the formulas of an edit: the words of the line above the table and of the reason why «Submit» waits (F80). */
export function afterFormulasText(state: Exclude<AfterFormulas, 'checking' | 'done'>): string {
  switch (state) {
    case 'calculating':
      return t('grid.formulasReady.calculating');
    case 'otherMonths':
      return t('grid.formulasReady.otherMonths');
    case 'failed':
      return t('grid.formulasReady.failed');
    case 'stale':
      return t('grid.formulasReady.stale');
    case 'owed':
      return t('grid.formulasReady.owed');
    case 'unread':
      return t('grid.formulasReady.unread');
  }
}
