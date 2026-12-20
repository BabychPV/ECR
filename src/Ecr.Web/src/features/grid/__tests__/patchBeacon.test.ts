import { afterEach, describe, expect, it, vi } from 'vitest';
import { sendPatchBeacon } from '../useCellPatch';
import type { PatchCellsRequest } from '@/api/types';

/**
 * The last batch of edits on tab close (`B-35`, `#38`).
 *
 * ⛔ The usual `apiFetch` does not fit here: `beforeunload` does not wait for
 * `await`. `keepalive: true` is the only thing the browser honours at that moment.
 */
describe('sendPatchBeacon', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  const request: PatchCellsRequest = {
    tableInstanceId: 700,
    periodKey: 202609,
    origin: 'UserEdit',
    rows: [{ rowKey: 'R1', baseVersion: '0x01', cells: [{ columnCode: 'C1', value: 5, isEmpty: false }] }],
  };

  it('надсилає PATCH на маршрут документа з keepalive: true', () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 200 }));

    sendPatchBeacon(42, request);

    // ⚠ D-134: without `keepalive: true` the browser aborts the request together with the
    // page - this line catches its absence.
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const [url, init] = fetchSpy.mock.calls[0]!;

    expect(url).toBe('/api/v1/documents/42/cells');
    expect(init).toMatchObject({
      method: 'PATCH',
      keepalive: true,
      credentials: 'include',
    });
    expect(JSON.parse(init?.body as string)).toEqual(request);
  });

  it('не кидає виняток, якщо fetch синхронно падає', () => {
    vi.spyOn(globalThis, 'fetch').mockImplementation(() => {
      throw new Error('мережа недоступна');
    });

    // ⚠ Called on page unload: there is nothing left to show an error on,
    // so the function must not throw further.
    expect(() => sendPatchBeacon(42, request)).not.toThrow();
  });

  /**
   * ⛔ `try/catch` around `fetch` catches only a SYNCHRONOUS throw (the test
   * above). A failure of the request itself - the network went down, the server returned an error -
   * arrives as a promise rejection, and `void fetch(...)` without `.catch()` leaves
   * it unhandled.
   *
   * ⚠ The proof is of this kind because a regular `expect` is powerless here: an unhandled
   * rejection is not returned from the function and not thrown in the test - it is visible
   * ONLY as a separate environment message. So the test listens to
   * `process.on('unhandledRejection')` - the channel through which V8 reports
   * a rejection that got no handler by the end of the microtask boundary.
   *
   * ⚠ The vitest listeners are removed for the duration of the check and put back: without
   * this the runner would catch the same rejection first and fail the WHOLE file
   * instead of letting one test fail honestly on its own `expect`.
   */
  it('відхилений fetch не лишає необробленого відхилення промісу', async () => {
    // ⛔ NOT `vi.spyOn(...).mockRejectedValue(...)`. A vitest mock keeps track of
    // `settledResults` and for that SUBSCRIBES itself to the returned promise -
    // i.e. it attaches a rejection handler in place of the code under test, and
    // the defect disappears from view (verified: with the mock the test is green even on
    // broken code). So the replacement is a plain function, by hand.
    const realFetch = globalThis.fetch;
    globalThis.fetch = (): Promise<Response> => Promise.reject(new Error('мережа впала'));

    const runnerListeners = process.listeners('unhandledRejection');
    process.removeAllListeners('unhandledRejection');

    const unhandled: unknown[] = [];
    const probe = (reason: unknown): void => {
      unhandled.push(reason);
    };
    process.on('unhandledRejection', probe);

    try {
      sendPatchBeacon(42, request);

      // ⚠ Neither awaiting the request nor a timeout: V8 reports an unhandled
      // rejection at the nearest microtask boundary, so it is enough to skip
      // one event loop tick.
      await new Promise((resolve) => {
        setTimeout(resolve, 0);
      });
    } finally {
      process.off('unhandledRejection', probe);
      for (const listener of runnerListeners) {
        process.on('unhandledRejection', listener);
      }
      globalThis.fetch = realFetch;
    }

    expect(unhandled.map((reason) => String(reason))).toEqual([]);
  });
});
