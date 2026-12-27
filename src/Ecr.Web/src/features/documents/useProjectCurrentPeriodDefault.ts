import { useEffect, useRef } from 'react';

/** /** Only what is needed from the project calendar row (`PeriodCalendarDto.periods`). */
interface PeriodLike {
  periodKey: number;
  isCurrent?: boolean;
}

/** /** The project's current period — the one the server marked (`isCurrent`, D-77); `null` — no marker. */
export function currentProjectPeriodKey(periods: readonly PeriodLike[] | undefined): number | null {
  return periods?.find((period) => period.isCurrent === true)?.periodKey ?? null;
}

/**
 * T2-12: a document page without `?periodKey` opened on the CALENDAR month (UTC), not on
 * the project's current period, — the operator ended up in an empty period (links from search, "My
 * tasks", document creation carry no period).
 *
 * ⚠ The calendar month stays only a temporary value until the project calendar responds; as soon as the
 * server names the current period, it is appended to the address (replaces the history entry). Once for each
 * link without a period: the page stays mounted when the next such link is followed. A period a person picks is in the address and is not overridden. If the period is already in the address
 * (the link carries it), the hook does nothing. No current marker — stays as it was.
 */
export function useProjectCurrentPeriodDefault(
  urlPeriod: number | null,
  periods: readonly PeriodLike[] | undefined,
  setPeriod: (value: number | null) => void,
): void {
  const decided = useRef(false);

  useEffect(() => {
    if (urlPeriod !== null) {
      decided.current = false;

      return;
    }

    if (decided.current) return;

    const key = currentProjectPeriodKey(periods);
    if (key === null) return;

    decided.current = true;
    setPeriod(key);
  }, [urlPeriod, periods, setPeriod]);
}
