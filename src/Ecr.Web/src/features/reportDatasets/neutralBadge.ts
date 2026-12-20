import { toneFills } from '@/shared/ui/StatusBadge';

/**
 * A neutral badge of the report dataset screens.
 *
 * ⛔ Not `variant="light" color="gray"`: in the light theme it is `gray[6]` on a 10 % fill
 * of the same color (≈2.9:1, AA fail) — measured in `StatusBadge.toneFills` and found
 * by the end-to-end test `reportDatasetsLive.spec.ts`. The pair is taken from the same table.
 */
export const neutralBadgeProps = {
  variant: 'default',
  bg: toneFills.neutral.bg,
  c: toneFills.neutral.text,
} as const;

/** State badge properties: a status color — `light`, `null` — a neutral pair. */
export function stateBadgeProps(color: string | null): typeof neutralBadgeProps | { variant: 'light'; color: string } {
  return color === null ? neutralBadgeProps : { variant: 'light', color };
}
