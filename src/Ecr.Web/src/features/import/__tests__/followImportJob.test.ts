import { afterEach, describe, expect, it, vi } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import { followImportJob } from '../followImportJob';

/**
 * `G1-07`: a background import (`202` + `jobId`) after the job's final state
 * re-reads the document/period slices. Before that the `202` branch invalidated only
 * `['jobs']`, and the grid showed data from before the import.
 *
 * ⚠ Deterministic: the waits between polls are replaced (`wait`), job states
 * are given by the `fetch` stub in the given order.
 */

function jobResponses(states: string[]): void {
  const queue = [...states];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (!url.includes('/api/v1/jobs/')) throw new Error(`неочікуваний запит: ${url}`);
      const state = queue.length > 1 ? queue.shift() : queue[0];

      return Promise.resolve(
        new Response(JSON.stringify({ id: 'job-1', state }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('followImportJob (G1-07)', () => {
  it('Running → Succeeded: зріз документа/періоду перечитано рівно після завершення', async () => {
    jobResponses(['Running', 'Running', 'Succeeded']);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    // A table slice of this document in the cache (the list of tables — from `document-tables`).
    client.setQueryData(['document-tables', 1, 202609], [{ tableInstanceId: 70, sheetDefId: 1 }]);
    client.setQueryData(['table-slice', 70, 202609], { rows: [] });
    client.setQueryData(['table-slice', 71, 202610], { rows: [] });

    const waits: number[] = [];

    const outcome = await followImportJob(client, 'job-1', 1, 202609, {
      pollMs: 5,
      wait: (ms) => {
        waits.push(ms);
        // While the job runs, the slice is NOT invalidated.
        expect(client.getQueryState(['table-slice', 70, 202609])?.isInvalidated).toBe(false);
        return Promise.resolve();
      },
    });

    expect(outcome).toBe('succeeded');
    expect(waits).toEqual([5, 5]);
    expect(client.getQueryState(['table-slice', 70, 202609])?.isInvalidated).toBe(true);
  });

  it('стан задачі прочитати не вдалося — зрізи однаково позначено застарілими', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(null, { status: 403 }))),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['table-slice', 70, 202609], { rows: [] });

    const outcome = await followImportJob(client, 'job-1', 1, 202609, { wait: () => Promise.resolve() });

    expect(outcome).toBe('unknown');
    expect(client.getQueryState(['table-slice', 70, 202609])?.isInvalidated).toBe(true);
  });

  /*
   * ⛔ X2-04: one polling failure (network drop, 503) ended tracking with state `unknown`, and
   * the slices were marked stale BEFORE the import finished.
   */
  it('минущий збій опитування (мережа, 503) не завершує стеження: далі Succeeded', async () => {
    const queue: ('network' | 'busy' | 'Running' | 'Succeeded')[] = ['network', 'busy', 'Running', 'Succeeded'];
    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        const step = queue.shift();
        if (step === 'network') return Promise.reject(new TypeError('Failed to fetch'));
        if (step === 'busy') return Promise.resolve(new Response(null, { status: 503 }));

        return Promise.resolve(
          new Response(JSON.stringify({ id: 'job-1', state: step }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['table-slice', 70, 202609], { rows: [] });

    const outcome = await followImportJob(client, 'job-1', 1, 202609, {
      wait: () => {
        // While the job has not finished, the slice is not invalidated.
        expect(client.getQueryState(['table-slice', 70, 202609])?.isInvalidated).toBe(false);

        return Promise.resolve();
      },
    });

    expect(outcome).toBe('succeeded');
    expect(queue).toEqual([]);
  });

  it('збої не безкінечні: після п’яти поспіль стеження здається зі станом unknown', async () => {
    const fetchMock = vi.fn(() => Promise.reject(new TypeError('Failed to fetch')));
    vi.stubGlobal('fetch', fetchMock);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    const outcome = await followImportJob(client, 'job-1', 1, 202609, { wait: () => Promise.resolve() });

    expect(outcome).toBe('unknown');
    expect(fetchMock).toHaveBeenCalledTimes(5);
  });
});
