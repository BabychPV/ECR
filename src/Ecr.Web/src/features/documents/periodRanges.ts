import { formatMonthName, formatMonthYear } from '@/shared/format/period';
import { t } from '@/shared/i18n';

/** From this many periods in a row on only the first and the last one are named. */
const ShortenedFrom = 3;

/**
 * Periods as a person says them: «January to March, May». Months of one year are named without it; periods of another kind, or of several years, have
 * the name the project gives them: «Q1 2026 to Q3 2026».
 *
 * @param periodKeys Periods in ascending order.
 * @param name Name of a period in its project.
 */
export function periodRanges(periodKeys: readonly number[], name: (periodKey: number) => string): string {
  const yearOf = (key: number): number => Math.trunc(key / 100);
  const oneYear = periodKeys.every((key) => yearOf(key) === yearOf(periodKeys[0] ?? key));
  const short = (key: number): string => {
    const full = name(key);
    return oneYear && full === formatMonthYear(yearOf(key), key % 100) ? formatMonthName(key % 100) : full;
  };

  const runs: number[][] = [];
  for (const key of periodKeys) {
    const last = runs[runs.length - 1];
    if (last !== undefined && last[last.length - 1] === key - 1) last.push(key);
    else runs.push([key]);
  }

  return runs
    .flatMap((run) => (run.length < ShortenedFrom
      ? run.map(short)
      : [t('documents.migratePeriodRange', { from: short(run[0] ?? 0), to: short(run[run.length - 1] ?? 0) })]))
    .join(', ');
}
