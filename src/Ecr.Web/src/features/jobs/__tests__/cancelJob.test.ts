import { afterEach, describe, expect, it, vi } from 'vitest';
import { cancelJob } from '@/features/jobs/api';

/**
 * Job cancellation: address and method.
 *
 * ⛔ The main assertion of the file is the ESCAPING of `jobId`. A background
 * job identifier looks like `IRecalculationJob#42`, and `#` in a URL starts a fragment:
 * unencoded it truncates the path to `/api/v1/jobs/IRecalculationJob`, and the server
 * honestly answers `404`. This very defect lived in `smoke.ps1` until step 17:
 * sixteen steps before it passed, because exactly one path segment broke,
 * and none of the 1800+ tests and none of the seven gates saw it.
 */

const original = globalThis.fetch;

afterEach(() => {
  globalThis.fetch = original;
});

/** Intercepts the request and returns the address and method that were sent. */
function capture(): { url: () => string; method: () => string | undefined } {
  let url = '';
  let method: string | undefined;

  globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    url = String(input);
    method = init?.method;

    return new Response(JSON.stringify({ jobId: 'IRecalculationJob#42' }), {
      status: 202,
      headers: { 'Content-Type': 'application/json' },
    });
  }) as typeof globalThis.fetch;

  return { url: () => url, method: () => method };
}

describe('скасування фонової задачі', () => {
  it('кодує # в ідентифікаторі — інакше шлях обривається на фрагменті', async () => {
    const sent = capture();

    await cancelJob('IRecalculationJob#42');

    expect(sent.url()).toBe('/api/v1/jobs/IRecalculationJob%2342/cancel');

    // ⚠ A separate assertion, not just the string match above: it fails with a readable
    // reason if someone "simplifies" the address back to a template without encoding.
    expect(sent.url()).not.toContain('#');
  });

  it('кодує і решту небезпечних символів сегмента', async () => {
    const sent = capture();

    // The slash must be encoded: otherwise one path segment
    // turns into two, and the route does not match at all.
    await cancelJob('Excel Export/2026#7');

    expect(sent.url()).toBe('/api/v1/jobs/Excel%20Export%2F2026%237/cancel');
  });

  it('це POST — скасування міняє стан, а не читає його', async () => {
    const sent = capture();

    await cancelJob('job-1');

    expect(sent.method()).toBe('POST');
  });

  it('повертає ідентифікатор задачі з відповіді 202', async () => {
    capture();

    const accepted = await cancelJob('IRecalculationJob#42');

    // ⚠ 202 is a promise, not a result: the client reads the `Cancelled` state afterwards
    // with a separate `GET /jobs/{jobId}`, and that is why the identifier must survive.
    expect(accepted.jobId).toBe('IRecalculationJob#42');
  });
});
