import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * UI-28: job log on the list template (mockup `screens-ops.js`
 * `/admin/jobs`, `32-jobs.png`).
 *
 * Guarded: explanation under the heading; running / queued / failed strip
 * counts the passed list and filters on click; search, type and state — in the address;
 * «only mine» — in the address and in the request; old `?id=` link opens the drawer;
 * a failed and a cancelled job say at what percent they stopped.
 */

const jobs = [
  { jobCode: 'Ecr.Application.Ports.IRecalculationJob', jobId: 'run-1', percent: 40, state: 'Running', startedAt: '2026-10-06T09:00:00Z', updatedAt: '2026-10-06T09:01:00Z', createdByDisplayName: 'Olena', documentId: 12 },
  { jobCode: 'Ecr.Application.Ports.IRecalculationJob', jobId: 'run-2', percent: 0, state: 'Queued', startedAt: '2026-10-06T09:02:00Z', updatedAt: '2026-10-06T09:02:00Z', createdByDisplayName: 'Olena' },
  { jobCode: 'Ecr.Application.Ports.IExcelExportJob', jobId: 'exp-1', percent: 35, state: 'Failed', startedAt: '2026-10-06T08:00:00Z', updatedAt: new Date(Date.now() - 60 * 60 * 1000).toISOString(), createdByDisplayName: null, errorCode: 'ECR-JOB-0409' },
  { jobCode: 'Ecr.Application.Ports.IExcelExportJob', jobId: 'exp-2', percent: 100, state: 'Succeeded', startedAt: '2026-10-06T07:00:00Z', updatedAt: '2026-10-06T07:01:00Z', createdByDisplayName: 'Taras', message: 'Export ready' },
];

const requested: string[] = [];

function respond(list: readonly Record<string, unknown>[] = jobs): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/api/v1/jobs/summary')) {
        return json(
          url.includes('mine=true')
            ? { running: 1, queued: 1, failed24h: 0, succeeded24h: 0, avgStartLatencyMs: null }
            : { running: 2, queued: 5, failed24h: 7, succeeded24h: 40, avgStartLatencyMs: 1440 },
        );
      }

      const one = /\/api\/v1\/jobs\/([^/?]+)$/.exec(url);
      if (one !== null) {
        const job = jobs.find((row) => row.jobId === decodeURIComponent(one[1] ?? ''));
        return job === undefined ? json(null, 404) : json({ ...job, error: null, message: job.message ?? null });
      }
      if (url.includes('/api/v1/jobs')) return json(url.includes('mine=true') ? list.slice(0, 2) : list);

      return json(null, 404);
    }),
  );
}

let location = '';

function LocationProbe(): JSX.Element | null {
  location = useLocation().search;
  return null;
}

function show(entry = '/admin/jobs'): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[entry]}>
        <QueryClientProvider client={client}>
          <JobsPage />
          <LocationProbe />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );

  return client;
}

function shownIds(): string[] {
  return Array.from(document.querySelectorAll('tbody [data-job-open]')).map((node) => node.getAttribute('data-job-open') ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage на шаблоні переліку (UI-28)', () => {
  it('пояснення під заголовком; смуга — лічильники СЕРВЕРА (`GET /jobs/summary`), не перелік', async () => {
    respond();
    show();

    await waitFor(() => expect(shownIds()).toHaveLength(4));
    // Exactly one explanation under the heading — in the explanation row, not a second `meta` (batch-2-a, defect 3).
    expect(screen.getAllByTestId('page-description').map((node) => node.textContent)).toEqual(['⟦jobs.description⟧']);
    expect(screen.getAllByText('⟦jobs.description⟧')).toHaveLength(1);

    const strip = screen.getByRole('group', { name: '⟦jobs.statsLabel⟧' });
    const value = (label: string): string =>
      within(strip).getByText(label).closest('[data-stat]')?.querySelector('[data-stat-value]')?.textContent ?? '';

    // ⛔ Mutation proof: restore the count over the list (`all.filter(…)`) —
    // it will be 1/1/1 instead of 2/5/7: the list is only recent jobs, and «failed
    // in a day» cannot be counted from it.
    expect(value('⟦jobs.statRunning⟧')).toBe('2');
    expect(value('⟦jobs.statQueued⟧')).toBe('5');
    expect(value('⟦jobs.statFailed⟧')).toBe('7');

    // Start delay — as a hint «in queue»: 1440 ms → 1.4 s.
    expect(document.body.innerHTML).toContain('⟦jobs.statLatency (seconds=1.4)⟧');
  });

  it('клац по показнику фільтрує перелік і пише стан в адресу', async () => {
    respond();
    show();

    await waitFor(() => expect(shownIds()).toHaveLength(4));
    fireEvent.click(screen.getByRole('button', { name: /⟦jobs.statFailed⟧/ }));

    await waitFor(() => expect(shownIds()).toEqual(['exp-1']));
    expect(location).toContain('state=Failed');
  });

  it('N4-03: плитка «failed in 24 h» не показує провалу старшого за добу; фільтр стану — показує', async () => {
    const old = { ...jobs[2], jobId: 'old-fail', updatedAt: '2026-01-01T00:00:00Z' };

    respond([...jobs, old]);
    show('/admin/jobs?state=Failed&since=24h');
    await waitFor(() => expect(shownIds()).toEqual(['exp-1']));
  });

  const at = (minutesAgo: number): string => new Date(Date.now() - minutesAgo * 60_000).toISOString();

  /** `count` failures, one per `stepMinutes`, newest first. */
  function failures(count: number, stepMinutes: number): Record<string, unknown>[] {
    return Array.from({ length: count }, (_, i) => ({ ...jobs[2]!, jobId: `old-${String(i)}`, updatedAt: at(i * stepMinutes) }));
  }

  /** The server that gives a list in pages and its number under the same filters; `hold` keeps an answer back. */
  function respondInPages(queue: readonly Record<string, unknown>[], hold: (url: URL, nth: number) => boolean = () => false): string[] {
    const asked: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL) => {
        const url = new URL(String(input), 'http://localhost');
        const json = (body: unknown): Promise<Response> =>
          Promise.resolve(new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } }));
        if (url.pathname !== '/api/v1/jobs' && url.pathname !== '/api/v1/jobs/count') return json(null);
        const label = `${url.pathname.slice('/api/v1/'.length)}${url.search}`;
        asked.push(label);
        const state = url.searchParams.get('state');
        const matching = queue.filter((job) => state === null || job['state'] === state);
        if (url.pathname === '/api/v1/jobs/count') return json({ total: matching.length });
        if (hold(url, asked.filter((one) => one === label).length)) return new Promise<Response>(() => {});
        const beforeId = url.searchParams.get('beforeId');
        const start = beforeId === null ? 0 : matching.findIndex((job) => job['jobId'] === beforeId) + 1;
        return json(matching.slice(start, start + 50));
      }),
    );
    return asked;
  }

  const loadMore = (): HTMLElement => screen.getByRole('button', { name: '⟦documents.more⟧' });

  it('a state with 120 jobs says 120 and gives all of them, page by page', async () => {
    const queue = [...failures(120, 60), { ...jobs[3]! }];
    const asked = respondInPages(queue);
    const after = (i: number): string => `before=${encodeURIComponent(String(queue[i]!['updatedAt']))}&beforeId=old-${String(i)}`;
    show('/admin/jobs?state=Failed&mine=1');

    expect(await screen.findByText('⟦common.shownOf (shown=50, total=120)⟧')).toBeTruthy();
    expect(shownIds()).toHaveLength(50);
    fireEvent.click(loadMore());
    expect(await screen.findByText('⟦common.shownOf (shown=100, total=120)⟧')).toBeTruthy();
    fireEvent.click(loadMore());
    expect(await screen.findByText('⟦list.allShown (shown=120)⟧')).toBeTruthy();

    expect(new Set(shownIds()).size).toBe(120);
    expect(screen.queryByRole('button', { name: '⟦documents.more⟧' })).toBeNull();
    // The number has the filters of the list, the boundary «only mine» included.
    expect(asked).toEqual([
      'jobs?mine=true&state=Failed',
      'jobs/count?mine=true&state=Failed',
      `jobs?mine=true&state=Failed&${after(49)}`,
      `jobs?mine=true&state=Failed&${after(99)}`,
    ]);
  });

  it('the total is asked on opening and then at most once a minute, not with every poll', async () => {
    const asked = respondInPages(failures(120, 60));
    const client = show('/admin/jobs?state=Failed');
    const counts = (): number => asked.filter((one) => one.startsWith('jobs/count')).length;
    const lists = (): number => asked.filter((one) => one.startsWith('jobs?')).length;
    expect(await screen.findByText('⟦common.shownOf (shown=50, total=120)⟧')).toBeTruthy();

    const started = Date.now();
    await client.refetchQueries({ queryKey: ['jobs', 'list'] });
    expect([lists(), counts()]).toEqual([2, 1]);

    const clock = vi.spyOn(Date, 'now').mockReturnValue(started + 61_000);
    await client.refetchQueries({ queryKey: ['jobs', 'list'] });
    expect([lists(), counts()]).toEqual([3, 2]);
    clock.mockRestore();
  });

  it('without filters the older jobs can be loaded too', async () => {
    respondInPages(failures(60, 1));
    show();

    expect(await screen.findByText('⟦common.shownOf (shown=50, total=60)⟧')).toBeTruthy();
    fireEvent.click(loadMore());
    await waitFor(() => expect(shownIds()).toHaveLength(60));
  });

  it('exactly one full page: all shown, nothing more to load', async () => {
    respondInPages(failures(50, 1));
    show();

    expect(await screen.findByText('⟦list.allShown (shown=50)⟧')).toBeTruthy();
    expect(screen.queryByRole('button', { name: '⟦documents.more⟧' })).toBeNull();
  });

  it('failures of the last day: past the day there is nothing more to load', async () => {
    // One per hour: 50 loaded reach far beyond the day, 24 or 25 of them are inside it.
    respondInPages(failures(120, 60));
    show('/admin/jobs?state=Failed&since=24h');

    expect(await screen.findByText(/^⟦jobs\.foundInLoaded \(found=2[45], count=50\)⟧$/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: '⟦documents.more⟧' })).toBeNull();
  });

  it('«Load more» during a poll still brings the page', async () => {
    // The second reading of the first page (the poll) never answers.
    respondInPages(failures(60, 1), (url, nth) => !url.searchParams.has('beforeId') && nth === 2);
    show();

    expect(await screen.findByText('⟦common.shownOf (shown=50, total=60)⟧')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '⟦jobs.refresh⟧' }));
    fireEvent.click(loadMore());

    await waitFor(() => expect(shownIds()).toHaveLength(60));
  });

  /** The server as it is: the state first, then the 50 newest. Two failures stand behind 60 newer successes. */
  function respondLikeServer(): string[] {
    const queue = [
      ...Array.from({ length: 60 }, (_, i) => ({ ...jobs[3]!, jobId: `ok-${String(i)}`, updatedAt: at(i) })),
      { ...jobs[2]!, jobId: 'fail-1', updatedAt: at(100) },
      { ...jobs[2]!, jobId: 'fail-2', updatedAt: at(200) },
    ];
    const lists: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(String(input), 'http://localhost');
        const json = (body: unknown): Response => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });
        if (url.pathname === '/api/v1/jobs/summary') return json({ running: 0, queued: 0, failed24h: 2, succeeded24h: 60, avgStartLatencyMs: null });
        if (url.pathname !== '/api/v1/jobs') return json(null);
        const state = url.searchParams.get('state');
        lists.push(state ?? '');
        return json(queue.filter((job) => state === null || job.state === state).slice(0, 50));
      }),
    );
    return lists;
  }

  it('the failures the tile counts open from it, however many newer jobs there are', async () => {
    respondLikeServer();
    show();
    await waitFor(() => expect(shownIds()).toHaveLength(50));

    fireEvent.click(screen.getByRole('button', { name: /⟦jobs.statFailed⟧/ }));

    await waitFor(() => expect(shownIds()).toEqual(['fail-1', 'fail-2']));
  });

  it.each([
    ['Cancelled', 'Cancelled'],
    // The server stores these as Succeeded and makes the finer state for the answer: asked by its own name it would refuse (422).
    ['SucceededWithErrors', 'Succeeded'],
    ['SucceededWithIssues', 'Succeeded'],
    ['FannedOut', 'Succeeded'],
  ])('the filter %s asks the server for %s', async (chosen, asked) => {
    const lists = respondLikeServer();
    show(`/admin/jobs?state=${chosen}`);

    await waitFor(() => expect(lists).toEqual([asked]));
  });

  // Type and search look through the jobs received: while there are more to load, a person must know that an older one can be missing.
  it.each([
    ['?q=taras', 'Search', true],
    ['?type=Ecr.Application.Ports.IExcelExportJob', 'the type', true],
    ['?q=taras&state=Succeeded', 'Search among one state', true],
    ['?state=FannedOut', 'a finer reading of Succeeded', true],
    ['', 'no search', false],
    ['?state=Succeeded', 'only the state, which the server filters', false],
    ['?q=taras&state=Failed', 'two failures, all received', false],
  ])('%s (%s): the line about the newest 50 is shown = %s', async (search, _what, expected) => {
    respondLikeServer();
    show(`/admin/jobs${search}`);
    await waitFor(() => expect(document.querySelector('tbody [data-job-open]') ?? screen.queryByText('⟦jobs.noMatch⟧')).not.toBeNull());

    expect(screen.queryByText('⟦jobs.newestOnly (count=50)⟧') !== null).toBe(expected);
  });

  it('N4-03: «усі провалені» (state без since) показує і старий провал', async () => {
    const old = { ...jobs[2], jobId: 'old-fail', updatedAt: '2026-01-01T00:00:00Z' };

    respond([...jobs, old]);
    show('/admin/jobs?state=Failed');
    await waitFor(() => expect(shownIds()).toEqual(['exp-1', 'old-fail']));
  });

  it('пошук і тип — з адреси; нічого не підійшло — «no match», а не «задач ще не було»', async () => {
    respond();
    show('/admin/jobs?type=Ecr.Application.Ports.IExcelExportJob&q=taras');

    await waitFor(() => expect(shownIds()).toEqual(['exp-2']));

    respond();
    show('/admin/jobs?q=nobody-here');
    expect(await screen.findByText('⟦jobs.noMatch⟧')).toBeTruthy();
    expect(screen.queryByText('⟦jobs.recentEmpty⟧')).toBeNull();
  });

  it('«лише мої» — в адресі (?mine=1) і в запиті до сервера', async () => {
    respond();
    show('/admin/jobs?mine=1');

    await waitFor(() => expect(shownIds()).toEqual(['run-1', 'run-2']));
    expect(requested.some((url) => url.endsWith('/api/v1/jobs?mine=true'))).toBe(true);
    // ⚠ The strip has the same boundary: without the right to the whole queue the server returns only own jobs.
    expect(requested.some((url) => url.endsWith('/api/v1/jobs/summary?mine=true'))).toBe(true);
    expect((screen.getByRole('checkbox', { name: '⟦jobs.mineOnly⟧' }) as HTMLInputElement).checked).toBe(true);
  });

  it('старе посилання ?id= відкриває шторку тієї самої задачі', async () => {
    respond();
    show('/admin/jobs?id=exp-1');

    // ⛔ Mutation proof: remove the translation of `?id=` into `?panel=` — there will be
    // no drawer, and links from `SourcesPage`/`RegistryImpactPage` and emails
    // will open the bare list.
    await waitFor(() => expect(location).toBe('?panel=exp-1'));
    const drawer = await waitFor(() => {
      const node = document.querySelector('[data-panel="exp-1"]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });

    expect(await within(drawer).findByText('⟦jobs.whyFailed⟧')).toBeTruthy();
    expect(within(drawer).getByText('⟦err.ECR-JOB-0409⟧')).toBeTruthy();
  });

  it('провалена задача каже, на скількох відсотках зупинилась; виконувана — смугою', async () => {
    respond();
    show();

    await waitFor(() => expect(shownIds()).toHaveLength(4));
    const failed = document.querySelector('[data-job-open="exp-1"]')?.closest('tr') as HTMLElement;
    expect(within(failed).getByText('⟦jobs.stoppedAt (percent=35)⟧')).toBeTruthy();

    const running = document.querySelector('[data-job-open="run-1"]')?.closest('tr') as HTMLElement;
    expect(within(running).getByRole('progressbar')).toBeTruthy();
  });
});
