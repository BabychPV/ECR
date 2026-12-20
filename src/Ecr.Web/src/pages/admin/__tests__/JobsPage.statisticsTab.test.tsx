import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { statisticsFetch, weekStatistics } from '@/features/jobs/statistics/__tests__/jobStatisticsFixtures';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * Jobs screen: «Journal» and «Statistics» tabs. The tab lives in the address (`?tab=stats`), the journal — without a parameter;
 * switching removes the parameters of the OTHER tab, so the journal filter does not leak into the statistics link and vice versa.
 */
const requested: string[] = [];
let search = '';

function Probe(): null {
  search = useLocation().search;

  return null;
}

function show(url: string): void {
  requested.length = 0;
  vi.stubGlobal('fetch', vi.fn(statisticsFetch(weekStatistics(), requested)));

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[url]}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <JobsPage />
          <Probe />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('JobsPage: вкладка статистики', () => {
  it('типово відкрито журнал; статистику не запитано', async () => {
    show('/admin/jobs');

    await waitFor(() => expect(screen.getByRole('tab', { name: '⟦jobs.tabJournal⟧' }).getAttribute('aria-selected')).toBe('true'));
    expect(document.querySelector('[data-job-stats]')).toBeNull();
    expect(requested).toHaveLength(0);
  });

  it('клац по вкладці: адреса отримує ?tab=stats без фільтрів журналу, панель довантажується й питає сервер', async () => {
    show('/admin/jobs?state=Failed&q=boiler');

    fireEvent.click(await screen.findByRole('tab', { name: '⟦jobs.tabStatistics⟧' }));

    await waitFor(() => expect(search).toContain('tab=stats'));
    expect(search).not.toContain('state=');
    expect(search).not.toContain('q=');
    await waitFor(() => expect(document.querySelector('[data-job-stats]')).not.toBeNull());
    await waitFor(() => expect(requested.length).toBeGreaterThan(0));
  });

  it('пряме посилання на статистику; повернення в журнал прибирає параметри статистики', async () => {
    show('/admin/jobs?tab=stats&period=month&group=author');

    await waitFor(() => expect(document.querySelector('[data-job-stats]')).not.toBeNull());
    await waitFor(() => expect(requested.some((url) => url.includes('groupBy=author'))).toBe(true));

    fireEvent.click(screen.getByRole('tab', { name: '⟦jobs.tabJournal⟧' }));

    await waitFor(() => expect(search).not.toContain('tab='));
    expect(search).not.toContain('period=');
    expect(search).not.toContain('group=');
    await waitFor(() => expect(document.querySelector('[data-job-stats]')).toBeNull());
  });
});
