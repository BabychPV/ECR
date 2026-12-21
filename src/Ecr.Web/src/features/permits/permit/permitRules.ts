import type { Permit } from '../api/types';

/**
 * What can be done with a permit in its state (mockup `PERMIT_SCREEN`, README §2): the server checks the same
 * (`ECR-PRM-4096`), the client just does not show a button that is guaranteed to be refused.
 */
export const PermitStatus = { Draft: 'Draft', Active: 'Active', Expired: 'Expired' } as const;

/** How many days before the end of a valid permit the screen warns (mockup: "ending within 120 days"). */
export const ExpiringWithinDays = 120;

export interface PermitCapabilities {
  /** The header can be changed: draft and active (server: expired — `notEditable`). */
  readonly editHeader: boolean;
  /**
   * Table rows can be changed.
   *
   * ⚠ This is a UI-ONLY rule: the server does not block writes to the tables of an expired permit (`permitsApi.ts`). So
   * an expired permit is read here, not changed, although the API would allow it.
   */
  readonly editRows: boolean;
  readonly activate: boolean;
  readonly end: boolean;
  readonly renew: boolean;
  readonly remove: boolean;
}

/** Capabilities by state; without the write right everything that writes is disabled. */
export function capabilities(status: string, mayEdit: boolean): PermitCapabilities {
  const draft = status === PermitStatus.Draft;
  const active = status === PermitStatus.Active;
  const expired = status === PermitStatus.Expired;

  return {
    editHeader: mayEdit && (draft || active),
    editRows: mayEdit && !expired,
    activate: mayEdit && draft,
    end: mayEdit && active,
    renew: mayEdit && (active || expired),
    remove: mayEdit && draft,
  };
}

/** An active permit that expires soon: how many days remain, otherwise `null`. */
export function expiringIn(permit: Pick<Permit, 'status' | 'endsInDays'>): number | null {
  if (permit.status !== PermitStatus.Active || permit.endsInDays === null) return null;
  return permit.endsInDays <= ExpiringWithinDays ? permit.endsInDays : null;
}
