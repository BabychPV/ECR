import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { testTheme } from '@/test/render';
import JobStatisticsPanel from '../JobStatisticsPanel';
import { statisticsFetch, totals, weekStatistics } from './jobStatisticsFixtures';

/**
 * The "Statistics" tab: the period, grouping and "mine only" reach the request ADDRESS (the bounds are local calendar moments),
 * the view state lives in the page address, and the server response becomes conclusions, metrics, a map and a table.
 *
 * ⛔ Mutations: send `window.from` without `toISOString` of local midnight (for example, a UTC date) — the first test goes red;
 * remove `mine` from the request — the third goes red (without the `System.ViewHealth` right the server would answer `403`).
 */
const Now = new Date(2026, 11, 8, 12);
const requested: string[] = [];
let search = '';

function Probe(): null {
  search = useLocation().search;

  return null;
}

function show(url: string, body = weekStatistics()): void {
  requested.length = 0;
  vi.stubGlobal('fetch', vi.fn(statisticsFetch(body, requested)));

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[url]}>
          <JobStatisticsPanel now={Now} />
          <Probe />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const one = <T extends HTMLElement>(selector: string): T => document.querySelector<T>(selector) as T;
const loaded = (): Promise<void> => waitFor(() => expect(document.querySelector('[data-job-stats-tile="runs"]')).not.toBeNull());
const paramsOf = (url: string): URLSearchParams => new URL(url, 'http://test').searchParams;
const segment = (root: string, value: string): HTMLElement => one(`${root} input[value="${value}"]`);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('JobStatisticsPanel', () => {
  it('типово — поточний тиждень: межі запиту — місцеві понеділки, групування за типом', async () => {
    show('/admin/jobs?tab=stats');
    await loaded();

    const params = paramsOf(requested[0] ?? '');
    expect(params.get('from')).toBe(new Date(2026, 11, 7).toISOString());
    expect(params.get('to')).toBe(new Date(2026, 11, 14).toISOString());
    expect(params.get('compareFrom')).toBe(new Date(2026, 10, 30).toISOString());
    expect(params.get('groupBy')).toBe('type');
    expect(params.has('mine')).toBe(false);

    // Current period: there is nowhere to go forward, there is no "Current" button.
    expect(one<HTMLButtonElement>('[data-job-stats-next]').disabled).toBe(true);
    expect(document.querySelector('[data-job-stats-current]')).toBeNull();
  });

  it('стрілка назад кладе якір в адресу й перезапитує; «Current» повертає без якоря', async () => {
    show('/admin/jobs?tab=stats');
    await loaded();

    fireEvent.click(one('[data-job-stats-prev]'));
    await waitFor(() => expect(search).toContain('at=2026-11-30'));
    await waitFor(() => expect(requested.some((url) => paramsOf(url).get('from') === new Date(2026, 10, 30).toISOString())).toBe(true));
    expect(one<HTMLButtonElement>('[data-job-stats-next]').disabled).toBe(false);

    fireEvent.click(one('[data-job-stats-current]'));
    await waitFor(() => expect(search).not.toContain('at='));
  });

  it('період, групування й «лише мої» доходять до запиту і до адреси сторінки', async () => {
    show('/admin/jobs?tab=stats&at=2026-11-03');
    await loaded();

    fireEvent.click(segment('[data-job-stats-period]', 'month'));
    // Changing the period kind resets the anchor: "month" is the current month, not the month of the old anchor.
    await waitFor(() => expect(search).toContain('period=month'));
    expect(search).not.toContain('at=');
    await waitFor(() => expect(requested.some((url) => paramsOf(url).get('from') === new Date(2026, 11, 1).toISOString())).toBe(true));

    fireEvent.click(segment('[data-job-stats-group]', 'project'));
    await waitFor(() => expect(requested.some((url) => paramsOf(url).get('groupBy') === 'project')).toBe(true));
    expect(search).toContain('group=project');

    fireEvent.click(one('[data-job-stats-mine] input, input[data-job-stats-mine]'));
    await waitFor(() => expect(requested.some((url) => paramsOf(url).get('mine') === 'true')).toBe(true));
  });

  it('відповідь стає висновками, показниками, картою, таблицею груп і переліком найдовших', async () => {
    show('/admin/jobs?tab=stats&at=2026-12-01');
    await loaded();

    expect([...document.querySelectorAll('[data-job-stats-finding]')].map((node) => node.getAttribute('data-job-stats-finding'))).toEqual([
      'slower',
      'waited',
      'failedTime',
    ]);
    expect(one('[data-job-stats-tile="runs"]').textContent).toContain('40');
    // Failures colour the runs tile hint.
    expect(one('[data-job-stats-tile="runs"] [data-job-stats-tile-hint]').textContent).toContain('⟦jobStats.tileRunsFailed (failed=2');

    // Map: 7 days × 24 hours; an hour with waiting above the threshold is marked.
    expect(document.querySelectorAll('[data-job-stats-heat] [data-heat-hour]')).toHaveLength(7 * 24);
    expect(document.querySelectorAll('[data-job-stats-heat] [data-waited]')).toHaveLength(1);
    expect(one('[data-job-stats-heat]').getAttribute('role')).toBe('img');

    // A group leads to the log of this type; a new group has no trend, a slowed one has.
    expect(one('[data-job-stats-open="Ecr.Application.Ports.IExcelExportJob"]').getAttribute('href')).toContain('type=Ecr.Application.Ports.IExcelExportJob');
    expect(one('[data-job-stats-trend="recalc:document"]').textContent).toBe('+100%');
    expect(document.querySelector('[data-job-stats-trend="Ecr.Application.Ports.ISourceSyncJob"]')).toBeNull();
    // Failures — the second line of the runs cell, only where there were any.
    expect(one('[data-job-stats-failed="recalc:document"]').textContent).toBe('⟦jobStats.failedCount (failed=2)⟧');
    expect(document.querySelectorAll('[data-job-stats-failed]')).toHaveLength(1);

    expect(one('[data-job-stats-run="IRecalculationJob#42"]').getAttribute('href')).toContain('panel=IRecalculationJob%2342');
    expect(one('[data-job-stats-slowest]').textContent).toContain('LAND-2026');
  });

  it('жодного запуску в обох періодах — порожній стан замість нулів', async () => {
    show('/admin/jobs?tab=stats', weekStatistics({ totals: totals({ runs: 0 }), previous: totals({ runs: 0 }), groups: [], slowest: [], hours: [] }));

    await waitFor(() => expect(document.body.textContent).toContain('⟦jobStats.emptyTitle⟧'));
    expect(document.querySelector('[data-job-stats-tile]')).toBeNull();
  });

  it('обрізаний набір і довгий перелік груп сказані словами', async () => {
    show('/admin/jobs?tab=stats', weekStatistics({ truncated: true, groupCount: 260 }));
    await loaded();

    expect(document.querySelector('[data-job-stats-truncated]')).not.toBeNull();
    expect(one('[data-job-stats-more]').textContent).toBe('⟦jobStats.groupsMore (shown=3, total=260)⟧');
  });
});
