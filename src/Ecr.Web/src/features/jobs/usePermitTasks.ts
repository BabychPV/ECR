import { useQuery, useQueryClient, type QueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { can, useSession } from '@/shared/session/useSession';
import type { CurrentUserDto } from '@/api/types';
import { mayWritePermits } from '@/features/permits/list/permitListRights';

export type PermitTasks = components['schemas']['PermitTasksDto'];
export type PermitTaskItem = components['schemas']['PermitTaskItemDto'];

/** The first rows are the most urgent ones: the drawer shows them and says that there are more. */
export const PermitTasksLimit = 50;

/** Polling while the drawer is open. */
const OpenedPollMs = 60_000;

/**
 * Freshness while the drawer is closed (the button counter): permits end by days, not by minutes. ⛔ Not shorter than the five minutes the server remembers:
 * asked sooner, it could answer with what was true before the exact answer on the button.
 */
const ClosedStaleMs = 300_000;

/** While the number is not known: the server has not finished its search, or the request has failed. The number comes by itself then. */
const UnknownPollMs = 30_000;

/** The right that opens the page of a permit, where the row leads. */
const PermitPagePermission = 'Registry.View';

/** The levels of a grant that let a person change what it is about (`GrantLevel`); reading is not one of them. */
const WritingLevels: readonly string[] = ['Write', 'Submit', 'Approve', 'Manage'];

/**
 * Whether the permits to renew are asked for: the person opens permits, and may change them - all, or by a grant on a registry. Which registry
 * belongs to a permit type is known to the server: with a grant on another one the answer is an empty list.
 */
function mayRenewPermits(me: CurrentUserDto | undefined): boolean {
  if (me === undefined || me.isSimulation || !can(me, PermitPagePermission)) return false;

  return (
    mayWritePermits(me) ||
    Object.entries(me.grants ?? {}).some(([resource, level]) => resource.startsWith('Registry:') && WritingLevels.includes(level))
  );
}

/** Both are under `['permits', 'list']`: an action on a permit asks again. */
const ExactKey = ['permits', 'list', 'tasks'] as const;
const CountKey = ['permits', 'list', 'tasks', 'count'] as const;

/** F354: the short answer from the memory of the server. Only the closed button asks for it: the search is expensive, and the button is on every page. */
const FromMemory = '&counter=true';

const ask = (more = ''): Promise<PermitTasks> => apiFetch<PermitTasks>(`/api/v1/me/permit-tasks?limit=${String(PermitTasksLimit)}${more}`);

/**
 * F295: the permits this person has to replace (`GET /api/v1/me/permit-tasks`): used by documents, nothing follows them, ended or ending
 * within 30 days (`ListMyPermitTasksHandler.DaysAhead`; the Permits page marks them earlier, `EndingSoonDays`).
 *
 * Only for who may renew a permit; for anybody else there is no request at all. This is the exact answer for the open drawer; the button has
 * `usePermitTaskCount`. What the button knows already is shown until it comes.
 */
export function usePermitTasks(opened: boolean): { readonly mine: boolean; readonly query: UseQueryResult<PermitTasks> } {
  const client = useQueryClient();
  const session = useSession();
  const mine = mayRenewPermits(session.data);
  const query = useQuery({
    queryKey: ExactKey,
    queryFn: async ({ signal }) => {
      const exact = await ask();
      signal.throwIfAborted();
      await tellButton(client, exact);

      return exact;
    },
    enabled: mine && opened,
    // ⛔ Not a part of the list: it would look like the whole.
    initialData: () => {
      const known = client.getQueryData<PermitTasks>(CountKey);

      return known?.isPartial === true ? undefined : known;
    },
    initialDataUpdatedAt: () => client.getQueryState(CountKey)?.dataUpdatedAt,
    refetchOnWindowFocus: true,
    refetchInterval: OpenedPollMs,
    staleTime: 0,
  });

  return { mine, query };
}

/** The button shows the exact answer from now on. ⛔ First its own request is dropped: an older count that comes later would replace this one. */
async function tellButton(client: QueryClient, exact: PermitTasks): Promise<void> {
  await client.cancelQueries({ queryKey: CountKey });
  client.setQueryData(CountKey, exact);
}

/**
 * F354: the same permits for the count on the button. It asks only while the drawer is closed; the open one tells it what it has read.
 *
 * ⛔ After an action on a permit (the key is invalidated) it asks for the exact answer once: the memory of the server may be older than the action.
 * A request that was on its way is dropped then, but its function runs on: it must neither ask again nor write an older answer (`signal`).
 */
export function usePermitTaskCount(opened: boolean): UseQueryResult<PermitTasks> {
  const client = useQueryClient();
  const session = useSession();
  const changed = (): boolean => client.getQueryState(CountKey)?.isInvalidated === true;

  return useQuery({
    queryKey: CountKey,
    queryFn: async ({ signal }) => {
      if (!changed()) {
        const remembered = await ask(FromMemory);
        signal.throwIfAborted();
        if (!changed()) return remembered;
      }
      const exact = await ask();
      signal.throwIfAborted();
      client.setQueryData(ExactKey, exact);

      return exact;
    },
    enabled: mayRenewPermits(session.data) && !opened,
    refetchOnWindowFocus: true,
    refetchInterval: ({ state }) => (state.status === 'error' || state.data?.isPartial === true ? UnknownPollMs : false),
    staleTime: ClosedStaleMs,
  });
}

/** The rows in the order of the server. The button is in the header of every page: an answer of another shape counts as empty. */
export function permitTaskItems(data: PermitTasks | null | undefined): readonly PermitTaskItem[] {
  return Array.isArray(data?.items) ? data.items : [];
}
