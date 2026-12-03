import { beforeEach, describe, expect, it } from 'vitest';
import { BackgroundMaxInFlight, resetBackgroundQueueForTests, runInBackground } from '@/api/backgroundQueue';

/**
 * login-docopen-speed (AC-4): фонові читання (стани 19 неактивних вкладок річного документа) не займають усі з'єднання
 * браузера — одночасно не більше `BackgroundMaxInFlight`, решта чекає у черзі FIFO.
 */
function deferred(): { promise: Promise<void>; done: () => void; fail: () => void } {
  let done = (): void => undefined;
  let fail = (): void => undefined;
  const promise = new Promise<void>((resolve, reject) => {
    done = resolve;
    fail = () => reject(new Error('збій'));
  });

  return { promise, done, fail };
}

describe('runInBackground — черга фонових читань', () => {
  beforeEach(resetBackgroundQueueForTests);

  it('20 запитів: одночасно не більше двох, порядок збережено, усі виконано', async () => {
    let active = 0;
    let peak = 0;
    const started: number[] = [];
    const gates = Array.from({ length: 20 }, () => deferred());
    const all = gates.map((gate, index) =>
      runInBackground(async () => {
        started.push(index);
        active += 1;
        peak = Math.max(peak, active);
        await gate.promise;
        active -= 1;

        return index;
      }),
    );

    await Promise.resolve();
    expect(started).toEqual([0, 1]);
    for (const gate of gates) {
      gate.done();
      await new Promise((resolve) => setTimeout(resolve, 0));
    }

    expect(await Promise.all(all)).toEqual(Array.from({ length: 20 }, (_, index) => index));
    expect(peak).toBe(BackgroundMaxInFlight);
    expect(started).toEqual(Array.from({ length: 20 }, (_, index) => index));
  });

  it('збій запиту звільняє слот: наступні не зависають', async () => {
    const failing = deferred();
    const first = runInBackground(() => failing.promise);
    const second = runInBackground(() => new Promise<void>(() => undefined));
    let thirdRan = false;
    const third = runInBackground(async () => {
      thirdRan = true;
    });

    await Promise.resolve();
    expect(thirdRan).toBe(false);
    failing.fail();
    await expect(first).rejects.toThrow('збій');
    await third;
    expect(thirdRan).toBe(true);
    void second;
  });
});
