import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 7, portion 2, P7b): the maintenance window of the nightly move of a year to the archive — state for the banner in
 * the app shell. No right needed (anyone signed in).
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of the responses here.
 */
export type MaintenanceWindowView = Schemas['MaintenanceWindowView'];
export type MaintenanceWindowNotice = Schemas['MaintenanceWindowNotice'];

/** Window state key — one per application (outside `queryKeys.ts`: one consumer, the shell). */
export const maintenanceWindowKey = ['maintenance-window'] as const;

/**
 * Polling interval: the announcement arrives 15 min before the start, the pause lasts hours, so a minute is fast enough, and
 * it is one cheap request per tab (the server reads from the node cache ~5 s). A hidden tab does not poll
 * (`refetchIntervalInBackground` is off), returning to the tab is one read (`refetchOnWindowFocus`).
 */
export const MaintenancePollMs = 60_000;

/** `GET /api/v1/maintenance/window` — the current window; `window = null` — no window. */
export function fetchMaintenanceWindow(): Promise<MaintenanceWindowView> {
  return apiFetch<MaintenanceWindowView>('/api/v1/maintenance/window');
}

/** Window state polled once per {@link MaintenancePollMs}; `enabled = false` — do not ask at all. */
export function useMaintenanceWindow(enabled: boolean): UseQueryResult<MaintenanceWindowView> {
  return useQuery({
    queryKey: maintenanceWindowKey,
    queryFn: fetchMaintenanceWindow,
    enabled,
    staleTime: MaintenancePollMs / 2,
    refetchInterval: MaintenancePollMs,
    refetchOnWindowFocus: true,
    // A banner polling failure is no reason for retries: the next poll is in a minute.
    retry: false,
  });
}
