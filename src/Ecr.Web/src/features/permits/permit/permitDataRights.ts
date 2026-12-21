import { can, useSession } from '@/shared/session/useSession';

/**
 * The right to maintain permits: create, change the header, table rows and manage the lifecycle
 * (server: `Registry.EditData` or a resource grant on the type's header registry — `PermitsController`).
 *
 * ⚠ Reading permits — `Registry.View` (route right). The client does not see a resource grant: a person with only a
 * grant without `Registry.EditData` sees the screen read-only, although the server would allow them to write. This is the
 * cautious side: a button that did not appear is better than a button that gives 403.
 */
export const PermitDataPermission = 'Registry.EditData';

/** Whether the CURRENT user may change permits: has the right and the session is not a simulation (a simulation only reads). */
export function useMayEditPermits(): boolean {
  const session = useSession();
  return can(session.data, PermitDataPermission) && session.data?.isSimulation !== true;
}
