import { t } from '@/shared/i18n';
import type { StatusTone } from '@/shared/ui/StatusBadge';

/**
 * Permit instance state (layout README §2): `Draft → Active → Expired` over `ValidFrom/ValidTo`.
 *
 * ⛔ This does not work through `StatusBadge`, and `StatusBadge` is not edited: its label is taken from
 * the catalog by the `status.<kind>.<state>` pair without an override, and the `version` states
 * (`Draft/Published/Deprecated`) would draw "Published" where the layout says "Active", and
 * "Deprecated" instead of "Expired". So the tone is from the same set (`StatusTone`, its own
 * `badgeLook` is read by `PermitStateBadge`), and the label — own keys `permits.state.*`.
 */
export const permitStates = ['Draft', 'Active', 'Expired'] as const;

export type PermitState = (typeof permitStates)[number];

export function isPermitState(value: string): value is PermitState {
  return (permitStates as readonly string[]).includes(value);
}

/**
 * Tone by state. Layout: `Active → Published`, `Draft → Draft`, `Expired → Archived` in `version`,
 * i.e. normal states are neutral, the finished one is faded (`KIT.md` §1.3: colour only for what is
 * wrong). An unknown server state — `warning`, as in `StatusBadge` (`UnknownStateTone`).
 */
export function permitStateTone(state: string): StatusTone {
  switch (state) {
    case 'Draft':
    case 'Active':
      return 'neutral';
    case 'Expired':
      return 'muted';
    default:
      return 'warning';
  }
}

/** State label. An unknown state is shown as is: an empty badge explains nothing. */
export function permitStateLabel(state: string): string {
  switch (state) {
    case 'Draft':
      return t('permits.state.Draft');
    case 'Active':
      return t('permits.state.Active');
    case 'Expired':
      return t('permits.state.Expired');
    default:
      return state;
  }
}

/** State index on the Draft → Active → Expired line; `-1` for unknown. */
export function permitStateStep(state: string): number {
  return (permitStates as readonly string[]).indexOf(state);
}
