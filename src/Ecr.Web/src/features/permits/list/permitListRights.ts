import { can, useSession } from '@/shared/session/useSession';

/**
 * Right to write permits: creation, activation, early termination, renewal, deleting a draft.
 * The server (`PermitsController`) requires the same right `Registry.EditData` for all these actions; reading
 * the list — `Registry.View` (everyone who sees the section has it).
 */
export const PermitWritePermission = 'Registry.EditData';

/** Whether there is a right to write permits in THIS session's NAME (minus simulation: it only reads). */
export function mayWritePermits(
  me: Parameters<typeof can>[0],
): boolean {
  return can(me, PermitWritePermission) && me?.isSimulation !== true;
}

/**
 * Whether the current user can write permits. While the session is not loaded — `false`: buttons do not appear
 * "on trust" and then disappear. An unavailable action is HIDDEN, not disabled.
 */
export function useMayWritePermits(): boolean {
  const session = useSession();

  return mayWritePermits(session.data);
}
