import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { can, useSession } from '@/shared/session/useSession';
import { mayWritePermits } from '@/features/permits/list/permitListRights';

export type PermitTasks = components['schemas']['PermitTasksDto'];
export type PermitTaskItem = components['schemas']['PermitTaskItemDto'];

/** The first rows are the most urgent ones: the drawer shows them and says that there are more. */
export const PermitTasksLimit = 50;

/** Polling while the drawer is open. */
const OpenedPollMs = 60_000;

/** Freshness while the drawer is closed (the button counter): permits end by days, not by minutes. */
const ClosedStaleMs = 300_000;

/** The right that opens the page of a permit, where the row leads. */
const PermitPagePermission = 'Registry.View';

/**
 * F295: the permits this person has to replace (`GET /api/v1/me/permit-tasks`): used by documents, nothing follows them, ended or ending
 * within 30 days (`ListMyPermitTasksHandler.DaysAhead`; the Permits page marks them earlier, `EndingSoonDays`).
 *
 * Only for who may renew a permit; for anybody else there is no request at all. The key is shared by the drawer block and the button counter,
 * and is under `['permits', 'list']`: an action on a permit asks again.
 */
export function usePermitTasks(opened: boolean): { readonly mine: boolean; readonly query: UseQueryResult<PermitTasks> } {
  const session = useSession();
  const mine = mayWritePermits(session.data) && can(session.data, PermitPagePermission);
  const query = useQuery({
    queryKey: ['permits', 'list', 'tasks'],
    queryFn: () => apiFetch<PermitTasks>(`/api/v1/me/permit-tasks?limit=${String(PermitTasksLimit)}`),
    enabled: mine,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    staleTime: opened ? 0 : ClosedStaleMs,
  });

  return { mine, query };
}

/** The rows in the order of the server. The button is in the header of every page: an answer of another shape counts as empty. */
export function permitTaskItems(data: PermitTasks | null | undefined): readonly PermitTaskItem[] {
  return Array.isArray(data?.items) ? data.items : [];
}
