import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * `U-09` for `/admin/jobs` — the same rule that was established in `U-08`: on the
 * screen exactly ONE empty state is visible at a time, the one explaining the nearest
 * obstacle.
 *
 * ⛔ It was: «Enter a job id» (watch card) → «Only my jobs» checkbox →
 * «No jobs yet» (log). A filter between two placeholders, and the screen reads as
 * broken. The card is SUBORDINATE to the log: the id is taken from there
 * with the «Watch» button, and on a clean database there is nowhere to take it from.
 *
 * ⛔ Mutation proof — remove `jobId !== null &&` before `<AsyncBoundary>` in
 * `JobsPage.tsx`: the first case turns RED (two level-4 headings).
 * The second case guards the opposite side — the card APPEARS as soon as
 * the id is in the address; substituting the condition with `false` turns it red.
 */

const SeededStrings: Record<string, string> = {
  'jobs.title': 'Jobs',
  'jobs.id': 'Job id',
  'jobs.pick': 'Enter a job id',
  'jobs.pickHint': 'Long operations return a job id; paste it here to follow the progress.',
  'jobs.watch': 'Watch',
  'jobs.findById': 'Find a job by id',
  'jobs.recentEmpty': 'No jobs yet',
  'jobs.mineOnly': 'Only my jobs',
  'jobs.mineOnlyHint': 'Others need System.ViewHealth.',
  'jobs.recentCode': 'Job',
  'jobs.recentState': 'State',
  'jobs.recentMessage': 'Message',
  'jobs.createdBy': 'Started by',
  'jobs.createdAt': 'Queued',
  'jobs.recentStarted': 'Started',
  'jobs.recentWatch': 'Watch',
};

const watched = {
  jobId: 'watched-job-1',
  state: 'Running',
  percent: 40,
  message: null,
  error: null,
  errorCode: null,
  correlationId: null,
  attempt: null,
  maxAttempts: null,
  createdAt: null,
  documentId: null,
  startedAt: '2026-09-23T09:00:00Z',
  updatedAt: '2026-09-23T09:01:00Z',
};

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      // ⚠ The order of checks is significant: the list address (`/api/v1/jobs?…`) and
      // the address of a single job (`/api/v1/jobs/{id}`) differ precisely
      // segment after `jobs`, and the reverse order would return the single-job card
      // for the list.
      if (/\/api\/v1\/jobs\/[^?]/.test(url)) return json(watched);
      if (url.includes('/api/v1/jobs')) return json([]);

      return json(null);
    }),
  );
}

function show(path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={client}>
          <JobsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Placeholder screen headings: `EmptyState`/`ForbiddenState` — `Title order={4}`. */
function emptyStateHeadings(): string[] {
  return screen.queryAllByRole('heading', { level: 4 }).map((node) => node.textContent ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: рівно один порожній стан (U-09)', () => {
  it('задачі не обрано і журнал порожній — на екрані лише «No jobs yet»', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show('/admin/jobs');

    await screen.findByText('No jobs yet');

    expect(
      emptyStateHeadings(),
      'на екрані більше одного порожнього стану',
    ).toEqual(['No jobs yet']);

    /*
     * ⛔ The text did not disappear from the product. ✎ UI-28: the id field moved from above
     * the log into the «Find a job by id» dialog (the mockup has no field on the screen):
     * «Enter a job id» is its placeholder (an attribute, not a text node), and
     * the explanation is the field's `description`. So BOTH are checked: no placeholders with this
     * heading and no field on the screen itself, while the hint in the dialog exists.
     */
    expect(screen.queryByRole('heading', { name: 'Enter a job id' })).toBeNull();
    expect(screen.queryByRole('textbox', { name: /Job id/ })).toBeNull();

    fireEvent.click(await screen.findByRole('button', { name: 'Find a job by id' }));

    expect((await screen.findByRole('textbox', { name: /Job id/ })).getAttribute('placeholder')).toBe(
      'Enter a job id',
    );
    expect(
      screen.getByText('Long operations return a job id; paste it here to follow the progress.'),
    ).toBeDefined();
  });

  it('ідентифікатор в адресі — шторка задачі на місці', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show('/admin/jobs?id=watched-job-1');

    // ⚠ The id is NOT in the form `ITypeJob-guid`, so `humanizeJobId` leaves
    // it as is — the card is visible by the same string as in the address.
    await screen.findByText('watched-job-1');

    // ✎ UI-28: the old `?id=` link opens the job drawer.
    // The drawer is DATA, not a placeholder: the only empty state on the screen is still
    // the journal one, and no second one appears next to the card.
    //
    // ⚠ On a narrow screen (jsdom) the drawer is modal, and the page under it is
    // hidden from the accessibility tree — so hidden headings are counted too.
    await waitFor(() =>
      expect(
        screen.queryAllByRole('heading', { level: 4, hidden: true }).map((node) => node.textContent ?? ''),
      ).toEqual(['No jobs yet']),
    );
  });
});
