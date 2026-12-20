import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { HealthPage } from '@/pages/admin/HealthPage';

/**
 * ✎ integ-job-windows-screen (AC-4): the `calcpurge` card links to the schedules tab of the jobs screen, rather than referring to
 * the configuration key; other cards have no such link.
 */
const report = {
  status: 'Degraded',
  totalDurationMs: 2,
  checks: [
    { name: 'calcpurge', status: 'Degraded', description: 'The cleanup has deleted nothing.', durationMs: 1, data: {} },
    { name: 'jobs', status: 'Healthy', description: 'The scheduler is running.', durationMs: 1, data: {} },
  ],
};

beforeEach(() => {
  vi.stubGlobal(
    'fetch',
    vi.fn(() => Promise.resolve(new Response(JSON.stringify(report), { status: 200, headers: { 'Content-Type': 'application/json' } }))),
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('картка прибирання прогонів веде на екран розкладів', () => {
  it('calcpurge — посилання на /admin/jobs?tab=windows; jobs — без посилання', async () => {
    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>
            <HealthPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    const link = await screen.findByText('⟦health.jobWindowsLink⟧');
    expect(link.closest('a')?.getAttribute('href')).toBe('/admin/jobs?tab=windows');
    expect(link.closest('[data-health-section]')?.getAttribute('data-health-section')).toBe('calcpurge');
    expect(document.querySelectorAll('[data-health-job-windows-link]')).toHaveLength(1);
  });
});
