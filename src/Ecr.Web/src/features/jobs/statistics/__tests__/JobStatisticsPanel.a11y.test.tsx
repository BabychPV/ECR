import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { mantineProviderProps } from '@/shared/theme/provider';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Themes } from '@/test/__tests__/a11yFixtures';
import JobStatisticsPanel from '../JobStatisticsPanel';
import { statisticsFetch, weekStatistics } from './jobStatisticsFixtures';

/**
 * The "Statistics" tab: axe without critical/serious violations in the light and dark themes — with conclusions, a workload
 * map (one picture with a summary for the screen reader), a groups table and a list of the longest runs.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('вкладка статистики задач — axe', () => {
  it.each(Themes)('тема %s: повний екран із даними', async (scheme) => {
    vi.stubGlobal('fetch', vi.fn(statisticsFetch(weekStatistics(), [])));

    render(
      <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter initialEntries={['/admin/jobs?tab=stats&at=2026-12-01']}>
            <main>
              <h1>Jobs</h1>
              <JobStatisticsPanel now={new Date(2026, 11, 8, 12)} />
            </main>
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );
    await waitFor(() => expect(document.querySelector('[data-job-stats-slowest]')).not.toBeNull());

    const violations = await findViolations(document.body);
    expect(violations, describeViolations(violations)).toHaveLength(0);
    expect(document.querySelector('[data-job-stats-heat]')?.getAttribute('aria-label')).toContain('⟦jobStats.heatSummary (');
  });
});
