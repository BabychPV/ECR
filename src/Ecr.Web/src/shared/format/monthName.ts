import { hasText, t } from '@/shared/i18n';

/**
 * Name of a month (1..12) from the texts of the product (`periods.month.N`), in the language of the interface; `null` when the texts are
 * not loaded yet. The one place that reads these keys: `period.ts` and the Kazakh dates of `datetime.ts` both take the name here.
 */
export function catalogMonthName(month: number): string | null {
  const monthKey = `periods.month.${String(month)}`;

  return hasText(monthKey) ? t(monthKey) : null;
}
