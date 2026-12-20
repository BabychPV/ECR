import { can, useSession } from '@/shared/session/useSession';

/**
 * The right to manage permit types (routes `/admin/permits/types[/:code]`, section strip, the "New type" button).
 *
 * Types are managed by the rights `Permit.EditType` / `Permit.PublishType` (seeded by the server, PM-04). The rest
 * (routes.ts, PermitsSubnav, PermitTypesPage, the type editor) read this constant.
 */
export const PermitTypesPermission = 'Permit.EditType';

/**
 * Whether the CURRENT user may change types: has the `PermitTypesPermission` right and the session is not a
 * simulation (a simulation only reads). While the session is not loaded — `false`: the edit buttons do not appear
 * "on trust" and then disappear.
 */
export function useMayEditPermitTypes(): boolean {
  const session = useSession();
  return can(session.data, PermitTypesPermission) && session.data?.isSimulation !== true;
}

/**
 * The right to PUBLISH a type (server: `Permit.PublishType`), like {@link PermitTypesPermission}.
 */
export const PermitTypesPublishPermission = 'Permit.PublishType';

/** Whether the CURRENT user may publish types: has {@link PermitTypesPublishPermission} and the session is not a simulation. */
export function useMayPublishPermitTypes(): boolean {
  const session = useSession();
  return can(session.data, PermitTypesPublishPermission) && session.data?.isSimulation !== true;
}
