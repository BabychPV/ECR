import { statusError, statusSuccess, surfaces } from './theme';

/**
 * ✎ policy-calendar (12.12): fills of the four phases of the policy calendar bar ("Manage policies") — not open yet → on time →
 * late edits → locked.
 *
 * ⛔ Solid fills, not 10–15 % tints: on the screenshot of the owner's draft in the dark theme the pale tones almost vanished against the background.
 * Each fill has ≥ 3:1 against every background the calendar lies on (`ground`/`surface`/`raised`, the `themeSurface` grid),
 * in both themes; neighbouring phases are also separated by lightness (≥ 1.5:1, except "not open yet" → "on time" in the dark theme — there the distinction
 * is carried by shape: "not open yet" is an empty outline without a fill, and the gap between segments). Colour is not the only carrier: the legend, text totals
 * of the lanes and the `aria-label` of each bar. The gate is `contrast.test.ts` ("policy calendar").
 */
export const policyCalendarPalette = {
  light: {
    notOpen: surfaces.light.borderStrong,
    onTime: statusSuccess[6],
    late: '#c77700',
    locked: statusError[7],
  },
  dark: {
    notOpen: surfaces.dark.muted,
    onTime: '#2b8a3e',
    late: '#fab005',
    locked: '#f03e3e',
  },
} as const;

/** Phases of the bar in legend order. */
export type PolicyCalendarPhase = keyof (typeof policyCalendarPalette)['light'];
