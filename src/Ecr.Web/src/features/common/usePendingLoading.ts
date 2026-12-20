import { useEffect, useState } from 'react';
import { DurationThresholdsMs } from '@/shared/ui/useDurationIndicator';

/**
 * A button's `loading` state by action duration (`ФВ-14.26`).
 *
 * ⛔ Not `loading={mutation.isPending}`: that turns the spinner on from the FIRST frame,
 * and an 80 ms action flashes it — exactly what `ФВ-14.26` has a lower bound against
 * ("`< 100 ms` — nothing"). Here `loading` turns on only after the threshold
 * `DurationThresholdsMs.inline` (one source of numbers with `useDurationIndicator`).
 *
 * ⚠ One timer, not the whole `useDurationIndicator`: the button needs only the boundary
 * "indicator / no indicator", while the hook would pull into the shared DocumentPage/
 * PeriodsPage chunk a second timer that nobody reads here (budget `D-132`).
 *
 * ⚠ Until the threshold is reached, Mantine does NOT block the button with the `loading` state, so
 * a repeated press is held back by the consumer's handler (`if (x.isPending) return`).
 */
export function usePendingLoading(pending: boolean): boolean {
  const [late, setLate] = useState(false);

  useEffect(() => {
    if (!pending) return undefined;

    const timer = setTimeout(() => setLate(true), DurationThresholdsMs.inline);

    return () => {
      clearTimeout(timer);
      setLate(false);
    };
  }, [pending]);

  // A finished action clears the spinner in the same render, not after an effect.
  return pending && late;
}
