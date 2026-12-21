import { afterEach, describe, expect, it, vi } from 'vitest';
import { runConsistencyCheck } from '@/features/jobs/api';

/**
 * On-demand run of the consistency check (`BE-30`).
 *
 * ⛔ Why the action exists at all: a consistency finding CANNOT be "acknowledged"
 * — a direct human decision (`Q15-03`), the finding disappears by itself when the next
 * check passes. So an on-demand run is the only way to remove from the list
 * a finding whose cause has already been eliminated.
 *
 * ⚠ The main assertion of the file — the REASON in the request body. The server requires it and
 * writes it to the security log; a call that sends an empty body would give `422` on every
 * press, and this could be seen only in the browser.
 */

const original = globalThis.fetch;

afterEach(() => {
  globalThis.fetch = original;
});

/** Intercepts the request and returns the address, method and body that were sent. */
function capture(): {
  url: () => string;
  method: () => string | undefined;
  body: () => string | undefined;
} {
  let url = '';
  let method: string | undefined;
  let body: string | undefined;

  globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    url = String(input);
    method = init?.method;
    body = typeof init?.body === 'string' ? init.body : undefined;

    return new Response(JSON.stringify({ jobId: 'IConsistencyCheckJob-7f3a' }), {
      status: 202,
      headers: { 'Content-Type': 'application/json' },
    });
  }) as typeof globalThis.fetch;

  return { url: () => url, method: () => method, body: () => body };
}

describe('прогін перевірки узгодженості на вимогу', () => {
  it('це POST на адресу перевірки, а не на чергу задач', async () => {
    const sent = capture();

    await runConsistencyCheck('Полагодили довідник');

    expect(sent.url()).toBe('/api/v1/consistency/run');
    expect(sent.method()).toBe('POST');
  });

  it('несе причину в тілі — без неї сервер відповідає 422', async () => {
    const sent = capture();

    await runConsistencyCheck('Полагодили довідник');

    expect(JSON.parse(sent.body() ?? '{}')).toEqual({ reason: 'Полагодили довідник' });
  });

  it('повертає ідентифікатор задачі з відповіді 202', async () => {
    capture();

    const accepted = await runConsistencyCheck('Полагодили довідник');

    // ⚠ 202 is a promise, not a result: the client reads the state separately with
    // `GET /jobs/{jobId}`, and that is why the identifier must survive, and together with
    // it the ready polling address.
    expect(accepted.jobId).toBe('IConsistencyCheckJob-7f3a');
    expect(accepted.statusUrl).toBe('/api/v1/jobs/IConsistencyCheckJob-7f3a');
  });
});
