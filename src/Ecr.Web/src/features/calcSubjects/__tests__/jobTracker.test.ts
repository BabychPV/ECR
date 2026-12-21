import { describe, expect, it } from 'vitest';
import { activeStateOf } from '../jobTracker';

/**
 * ✎ integ-pi-sync-b71 (review L LOW): sync job state for the «Source» step. A failed state request is «Unknown», not «queued»:
 * otherwise the drawer would show «queued» for a job the server said nothing about.
 *
 * ⛔ Proof: in `activeStateOf` remove the `unreadable` branch — «state request failed» goes red.
 */
describe('activeStateOf', () => {
  it('без задачі — немає стану', () => {
    expect(activeStateOf(false, undefined, false)).toBeUndefined();
  });

  it('до першої відповіді і в черзі — Queued; виконується — Running; завершена — немає', () => {
    expect(activeStateOf(true, undefined, false)).toBe('Queued');
    expect(activeStateOf(true, 'Queued', false)).toBe('Queued');
    expect(activeStateOf(true, 'Running', false)).toBe('Running');
    expect(activeStateOf(true, 'Succeeded', false)).toBeUndefined();
  });

  it('запит стану впав — Unknown, а не Queued', () => {
    expect(activeStateOf(true, undefined, true)).toBe('Unknown');
  });
});
