import { EcrApiError } from '@/api/client';

/** The nearest valid period to `key` (by key distance; equidistant — the earlier one); `null` - the list is empty. */
export function nearestPeriod(periods: readonly number[], key: number): number | null {
  let best: number | null = null;
  for (const candidate of periods) {
    if (best === null) {
      best = candidate;
      continue;
    }

    const distance = Math.abs(candidate - key);
    const bestDistance = Math.abs(best - key);
    if (distance < bestDistance || (distance === bestDistance && candidate < best)) best = candidate;
  }

  return best;
}

/** Server refusal `422 ECR-PRD-0422`: the period does not belong to the document's project. */
export function isPeriodOutsideProject(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.errorCode === 'ECR-PRD-0422';
}
