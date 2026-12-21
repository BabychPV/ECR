import { useEffect, useState } from 'react';

/**
 * Action indication phase by its duration (`FR-14.26`).
 *
 * - `none` — the action lasts less than `inline` ms or not at all: nothing;
 * - `inline` — indicator on the control itself (button state);
 * - `progress` — progress with text (`DurationProgress`).
 *
 * ⚠ The fourth phase ("> 10 s — background job with `jobId`", `FR-14.8`) is deliberately
 * absent here: it is decided by the SERVER with a `202` response with `jobId`, not by a client timer.
 * A synchronous request that outlives 10 s stays in `progress` — move it to
 * background — the client cannot, because there is no server job for it.
 */
export type DurationPhase = 'none' | 'inline' | 'progress';

/**
 * `FR-14.26` boundaries in milliseconds; they match the budgets of `tz/08` §8.2.
 *
 * ⛔ Single source of the numbers: components take the phase from the hook and do not write their own
 * `setTimeout(…, 100)`, otherwise the boundaries would drift apart silently.
 */
export const DurationThresholdsMs = {
  /** From this duration — an indicator on the element. */
  inline: 100,
  /** From this duration — progress with text. */
  progress: 1000,
  /** From this duration — a background job with `jobId` (decided by the server). */
  background: 10_000,
} as const;

/**
 * Indication phase for an action that is currently `pending`.
 *
 * ⛔ No flicker: a phase turns on only AFTER its threshold. An action that
 * finished in 80 ms shows nothing — not even for one frame. A spinner that
 * flashed and vanished distracts more than no indication at all (which is why
 * `FR-14.26` has a lower bound).
 *
 * ⚠ While the phase is `none`, the control is NOT blocked by the `loading` state —
 * protection against a repeated press lies with the consumer (an
 * `isPending` check in the handler), not with the button's appearance.
 */
export function useDurationIndicator(pending: boolean): DurationPhase {
  const [phase, setPhase] = useState<DurationPhase>('none');

  useEffect(() => {
    if (!pending) return undefined;

    const toInline = setTimeout(() => setPhase('inline'), DurationThresholdsMs.inline);
    const toProgress = setTimeout(() => setPhase('progress'), DurationThresholdsMs.progress);

    return () => {
      clearTimeout(toInline);
      clearTimeout(toProgress);
      // Reset happens in cleanup, not in the effect body: the next action
      // starts from `none`, not from the previous action's phase.
      setPhase('none');
    };
  }, [pending]);

  // ⚠ A finished action clears the indication in THE SAME render, not after the effect:
  // otherwise there would be a frame with a spinner between `pending: false` and cleanup.
  return pending ? phase : 'none';
}
