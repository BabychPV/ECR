import { describe, expect, it } from 'vitest';
import { activeStateOf } from '../jobTracker';

/**
 * ✎ integ-pi-sync-b71 (огляд L LOW): стан задачі синку для кроку «Джерело». Запит стану, що впав, — «Unknown», а не «у черзі»:
 * інакше шторка показувала б «у черзі» задачі, про яку сервер нічого не сказав.
 *
 * ⛔ Доказ: у `activeStateOf` прибрати гілку `unreadable` — «запит стану впав» червоний.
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
