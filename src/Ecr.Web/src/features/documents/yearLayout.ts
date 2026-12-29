import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';

/**
 * ✎ D-474, item 5: «the month choice in a document is shown only where the document has several copies».
 *
 * A document whose project's typical version has the `YearWithMonthColumns` layout is ONE copy per year: months live as
 * columns, each cell belongs to exactly one period (month column m — period m, non-monthly input — the year
 * anchor). The month switcher in the header of such a document would only change the address without a new copy, so there is none.
 *
 * ⚠ `null`/`PerMonthCopies` (and any unknown value) — behaviour as before D-474.
 *
 * F250: in a project of quarters or of periods of its own the server keeps a copy for every period, whatever the layout: such a document has no
 * anchor to go to, and led to the first period nobody could open the others. An unknown `periodKind` counts as months, as before.
 */
export function isYearLayout(templateLayout: string | null | undefined, periodKind?: string | null): boolean {
  return templateLayout === 'YearWithMonthColumns' && periodKind !== 'Quarterly' && periodKind !== 'Custom';
}

type PeriodState = components['schemas']['PeriodState'];

/** Only what is needed from a project calendar row (`PeriodCalendarDto.periods`). */
interface PeriodLike {
  periodKey: number;
  isCurrent?: boolean;
}

/**
 * Calendar for choosing the default period of a document with the «year» layout: the «current» mark is moved to the
 * year ANCHOR of the current period — the smallest calendar key in the same year (`PeriodKey = year·100 + number`; the same
 * anchor as in `IMonthColumnRouter` on the server).
 *
 * ⚠ Without a current mark — the calendar as is (the hook selects nothing, as before).
 */
export function yearAnchorCalendar<T extends PeriodLike>(periods: readonly T[] | undefined): readonly PeriodLike[] | undefined {
  const current = periods?.find((period) => period.isCurrent === true);
  if (periods === undefined || current === undefined) return periods;

  const year = Math.floor(current.periodKey / 100);
  const anchor = Math.min(
    ...periods.filter((period) => Math.floor(period.periodKey / 100) === year).map((period) => period.periodKey),
  );

  return [{ periodKey: anchor, isCurrent: true }];
}

/**
 * ✎ LAND-YEAR L7a: the year anchor of `periodKey` — the smallest project calendar key in the same year (the same anchor as in
 * `IMonthColumnRouter` on the server). A «year» document has one copy per year, so any month `?periodKey` (the year
 * strip in the list, an old link) leads to the anchor. No months of this year in the calendar or the calendar has not arrived yet —
 * `null` (the unknown is not redirected anywhere).
 */
export function yearAnchorOf(periods: readonly number[] | undefined, periodKey: number): number | null {
  const year = Math.floor(periodKey / 100);
  const months = (periods ?? []).filter((key) => Math.floor(key / 100) === year);

  return months.length === 0 ? null : Math.min(...months);
}

/**
 * ✎ LAND-YEAR L7a: «Year YYYY» — the period name of a «year» document in lock banners, the inspector and logs (instead of the name
 * of the anchor month «January 2026», which read as «January is open»). The same key as the header chip (`YearLayoutChips`).
 */
export function yearLabel(periodKey: number): string {
  return t('calcResults.yearChip', { year: Math.floor(periodKey / 100) });
}

/** ✎ LAND-YEAR L7a: anchors of all calendar years, ascending, — period choice for a «year» document (without months). */
export function yearAnchors(periods: readonly number[] | undefined): number[] | undefined {
  if (periods === undefined) return undefined;
  const byYear = new Map<number, number>();
  for (const key of periods) {
    const year = Math.floor(key / 100);
    const seen = byYear.get(year);
    if (seen === undefined || key < seen) byYear.set(year, key);
  }

  return [...byYear.values()].sort((a, b) => a - b);
}

/**
 * Period state for the lock of a DOCUMENT with the «year» layout — an aggregate over the months of the calendar year `periodKey` (mirror of
 * `AnnualPeriodRule.AggregateState` on the server): any `Open`/`Scheduled` → `Open`; otherwise any `Grace` → `Grace`; all `Closed`
 * → `Closed`.
 *
 * ⛔ D-474: a year document opens on the anchor (the smallest month of the year), and the lock was computed from the ANCHOR state: a closed
 * January made the whole annual sheet read-only with the «period closed» banner, although the server accepts the write — month
 * column m is subject to the state of month m, non-monthly input — to the annual aggregate. Closed month columns are locked by the server itself
 * (`cellPermissions` of the snapshot), so the document is locked only when the whole year is closed.
 *
 * ⚠ No months of the year in the calendar (or the calendar has not arrived yet) — `undefined`: the unknown does not lock (`documentLockOf`).
 */
export function yearAggregatePeriodState(
  periods: readonly { periodKey: number; state?: PeriodState | null }[] | undefined,
  periodKey: number,
): PeriodState | undefined {
  const year = Math.floor(periodKey / 100);
  const states = (periods ?? [])
    .filter((period) => Math.floor(period.periodKey / 100) === year)
    .map((period) => period.state);
  if (states.length === 0 || states.some((state) => state === undefined || state === null)) return undefined;
  if (states.some((state) => state === 'Open' || state === 'Scheduled')) return 'Open';

  return states.includes('Grace') ? 'Grace' : 'Closed';
}
