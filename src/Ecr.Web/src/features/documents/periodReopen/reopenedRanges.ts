import { formatMonthName, formatPeriodKey } from '@/shared/format';

/** An active exception «month reopened for the document» (`reopenedPeriods` of the card). */
export interface ReopenedMonth {
  readonly periodKey: number;
  readonly openUntil: string;
}

/** A range of adjacent months with the SAME deadline. */
export interface ReopenedRange {
  readonly from: number;
  readonly to: number;
  /** Deadline in words in the site's time zone (the same text for all months of the range). */
  readonly until: string;
  /** «Jan–Sep 2026», «Sep 2026», «Dec 2025–Feb 2026». */
  readonly months: string;
}

/** Next month of a `yyyyMM` key (December → January of the next year). */
function nextMonth(periodKey: number): number {
  return periodKey % 100 === 12 ? (Math.trunc(periodKey / 100) + 1) * 100 + 1 : periodKey + 1;
}

/** Short month name («Jan»): the first three letters of the full name in the interface language. */
function shortMonth(periodKey: number): string {
  return formatMonthName(periodKey % 100).slice(0, 3);
}

/** Range label: one month — the full name; within a year — «Jan–Sep 2026»; across a year — «Dec 2025–Feb 2026». */
export function rangeLabel(from: number, to: number, kind?: string): string {
  if (from === to) return formatPeriodKey(from, kind);
  // The number of a quarter is not a month: both ends by their own names.
  if (kind !== undefined) return `${formatPeriodKey(from, kind)}–${formatPeriodKey(to, kind)}`;
  const fromYear = Math.trunc(from / 100);
  const toYear = Math.trunc(to / 100);

  return fromYear === toYear
    ? `${shortMonth(from)}–${shortMonth(to)} ${String(toYear)}`
    : `${shortMonth(from)} ${String(fromYear)}–${shortMonth(to)} ${String(toYear)}`;
}

/**
 * ✎ b14 doc-notices-compact (human 25.11: «these messages take a lot of space»): reopened months — one chip in
 * the header instead of a list of 9 rows. Adjacent months with the SAME deadline collapse into a range; different deadlines (or
 * a gap) — separate ranges, in ascending month order.
 *
 * @param untilText deadline in words (site time zone); months with the same deadline TEXT — one range: the person sees
 *   the text, and two moments within one minute are one deadline for them.
 * @param kind `PeriodKind` of a document whose periods are not months.
 */
export function reopenedRanges(
  periods: readonly ReopenedMonth[],
  untilText: (openUntil: string) => string,
  kind?: string,
): ReopenedRange[] {
  const sorted = [...periods].sort((a, b) => a.periodKey - b.periodKey);
  const ranges: { from: number; to: number; until: string }[] = [];

  for (const period of sorted) {
    const until = untilText(period.openUntil);
    const last = ranges.at(-1);
    if (last !== undefined && last.until === until && nextMonth(last.to) === period.periodKey) {
      last.to = period.periodKey;
    } else {
      ranges.push({ from: period.periodKey, to: period.periodKey, until });
    }
  }

  return ranges.map((range) => ({ ...range, months: rangeLabel(range.from, range.to, kind) }));
}
