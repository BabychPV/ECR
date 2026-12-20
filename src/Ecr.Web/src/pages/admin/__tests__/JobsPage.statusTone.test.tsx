import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';
import { statusTable } from '@/shared/ui/StatusBadge';

/**
 * The job state is colored by the suite, not by the page itself.
 *
 * ⛔ Here stood its own `stateColor(state)`, and its `default: 'blue'` was not
 * a «fallback color» but an assertion: `Unknown` and `Unavailable` — i.e.
 * the scheduler's failure to ANSWER about the job (`QuartzJobScheduler.cs:365`,
 * `:369`: the scheduler is off or the id no longer exists) — were drawn
 * in exactly the same blue as `Queued`. The operator saw «job queued» where
 * nothing is known about the job. `statusTable.job` separates these cases:
 * `Queued` — neutral, `Unknown`/`Unavailable` — `warning`.
 *
 * ⚠ The tone is read from the markup (`data-status-tone`), not from the CSS color: the color is
 * a consequence of the tone via `toneFills`. The contrast of the tones themselves is guarded by
 * `shared/ui/__tests__/statusBadgeContrast.test.ts`.
 */
function jobWith(state: string, n: number) {
  return {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: `IRecalculationJob#${String(n)}`,
    percent: 10 * n,
    startedAt: '2026-09-19T09:58:00Z',
    state,
    updatedAt: '2026-09-19T10:00:00Z',
  };
}

/*
 * ⚠ ALL seven states of the server list at once, plus an eighth — unknown.
 * A test on a single `Failed` would stay green even when all states became
 * red: the proof is the distinction, not the presence of one tone.
 */
const states = [
  'Queued',
  'Running',
  'Succeeded',
  'Failed',
  'Cancelled',
  'Unknown',
  'Unavailable',
  'Superseded',
];

const jobs = states.map((state, index) => jobWith(state, index + 1));

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/jobs')) {
        return new Response(JSON.stringify(jobs), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 404 });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/admin/jobs']}>
        <QueryClientProvider client={client}>
          <JobsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

function badgeOf(state: string): Element | null {
  return document.querySelector(`[data-status-state="${state}"]`);
}

function toneOf(state: string): string | null {
  return badgeOf(state)?.getAttribute('data-status-tone') ?? null;
}

/**
 * Waits until the job list is rendered.
 *
 * ⚠ The «rendered» sign — one start moment per row. The singular would fail
 * on «found multiple elements», i.e. on its own locator, not on the subject
 * of the test, so we count all.
 *
 * ✎ 2026-09-19, A BEHAVIOUR CHANGE. Here stood
 * `findAllByText('2026-09-19T09:58:00Z')` — a search for the server's RAW string as
 * visible text. Since the moment is drawn by `Timestamp` (`UI-07`), the screen has a
 * readable form, and the raw string remained in `dateTime`. The locator was moved
 * to the attribute: it is bound to the value more precisely than a text match, and does not
 * depend on the suite's language.
 */
async function ready(): Promise<void> {
  await waitFor(() =>
    expect(document.querySelectorAll('time[datetime="2026-09-19T09:58:00Z"]')).toHaveLength(
      states.length,
    ),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: тон стану задачі приходить із набору', () => {
  it('сім станів сервера — і вони РІЗНІ, а не один колір на всіх', async () => {
    mockFetch();
    show();
    await ready();

    // ⛔ Mutation proof (RED if `stateColor` is restored): the local helper
    // leaves neither `data-status-tone` nor `data-status-state` in the markup, so
    // every row below becomes `expected null to be …`.
    expect(toneOf('Failed')).toBe('danger');
    expect(toneOf('Running')).toBe('info');
    expect(toneOf('Cancelled')).toBe('muted');
    expect(toneOf('Queued')).toBe('neutral');
    expect(toneOf('Succeeded')).toBe('neutral');
  });

  it('«планувальник не відповів» — не те саме, що «задача в черзі»', async () => {
    mockFetch();
    show();
    await ready();

    /*
     * ⛔ The main assertion of this file and exactly the difference that did not exist:
     * the old helper's `default: 'blue'` covered `Queued`, `Unknown` and
     * `Unavailable` with one color. `Unknown`/`Unavailable` are NOT a job
     * error (then it would be `danger`, and the operator would hunt for a failure that did not happen),
     * but a failure to answer about it.
     */
    expect(toneOf('Unknown')).toBe('warning');
    expect(toneOf('Unavailable')).toBe('warning');
    expect(toneOf('Queued')).toBe('neutral');

    expect(toneOf('Unknown')).not.toBe(toneOf('Queued'));
    expect(toneOf('Unknown')).not.toBe('danger');
  });

  it('стан, якого набір не знає, позначений невідомим, а не мовчки перефарбований', async () => {
    /*
     * ⛔ Not a hypothesis: `JobSummary.state` and `JobStatus.state` reach
     * the client as a plain `string` (`schema.d.ts:9452`, `:9476`), so a new server
     * state will arrive without a single compiler complaint.
     */
    expect(statusTable.job['Superseded'], 'фікстура має бути СПРАВДІ невідомим станом').toBeUndefined();

    mockFetch();
    show();
    await ready();

    expect(badgeOf('Superseded')?.getAttribute('data-status-known')).toBe('false');
    expect(toneOf('Superseded')).toBe('warning');

    // A known state is marked as known — the attribute is not a constant.
    expect(badgeOf('Failed')?.getAttribute('data-status-known')).toBe('true');
  });

  it('підпис бере рядок каталогу, а не друкує код сервера', async () => {
    mockFetch();
    show();
    await ready();

    /*
     * ⚠ This file does not load the catalog, so `t()` returns the marked key
     * (`D-138`) — and the key itself is the proof that the label went through `t()`, not
     * through `{job.state}`. The `status.job.*` strings already live in `09-seed.sql`; that
     * they are there and non-empty is proven by `shared/ui/__tests__/StatusBadge.test.tsx`.
     */
    expect(badgeOf('Failed')?.textContent).toBe('⟦status.job.Failed⟧');
    expect(badgeOf('Failed')?.textContent).not.toBe('Failed');
  });
});
