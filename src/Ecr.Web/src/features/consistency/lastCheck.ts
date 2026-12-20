import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { ConsistencyIssuesKey } from '@/features/jobs/useConsistencyRun';

/**
 * Codes of the consistency check job in the queue: the nightly schedule sets a specific class, a manual run — a port
 * (`ConsistencyCheckJob` remarks), so the "last check" is the fresher of the two.
 */
const CheckJobCodes = ['Ecr.Infrastructure.Jobs.ConsistencyCheckJob', 'Ecr.Application.Ports.IConsistencyCheckJob'];

/** The latest `updatedAt` among the job list responses; `null` — no successful run. */
export function latestCheckTime(lists: readonly unknown[]): string | null {
  let latest: string | null = null;

  for (const list of lists) {
    if (!Array.isArray(list)) continue;

    for (const job of list as readonly unknown[]) {
      const updatedAt = (job as { updatedAt?: unknown } | null)?.updatedAt;
      if (typeof updatedAt !== 'string') continue;
      if (latest === null || Date.parse(updatedAt) > Date.parse(latest)) latest = updatedAt;
    }
  }

  return latest;
}

/**
 * The moment of the last SUCCESSFUL consistency check (human decision 12.11: the journal is a snapshot at the check moment,
 * so the screen must say which moment).
 *
 * ⚠ From the job list (`GET /api/v1/jobs?code=…&state=Succeeded&limit=1`, right `System.ViewHealth` — the same one that
 * opens the screen), without a new field in the contract. Progress records have retention: when they are already removed, there is no
 * "last check" row, rather than an invented time. The key is under `ConsistencyIssuesKey`, so a successful "Run check now"
 * refreshes it too.
 */
export function useLastConsistencyCheck(): string | null {
  const query = useQuery({
    queryKey: [...ConsistencyIssuesKey, 'last-check'],
    queryFn: async () =>
      latestCheckTime(
        await Promise.all(
          CheckJobCodes.map((code) =>
            apiFetch<unknown>(`/api/v1/jobs?code=${encodeURIComponent(code)}&state=Succeeded&limit=1`),
          ),
        ),
      ),
    retry: false,
  });

  return query.data ?? null;
}
