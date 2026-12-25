import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * `X-22`: at 1280 the job list was wider than the screen (live: table 1114 px
 * in a 996 window), and «Started»/«Watch» stood past the right edge. The widest is
 * the job message.
 *
 * ✎ UI-28: the message is the second line of the job name (mockup `twoLine`), and
 * there is no actions column at all.
 */

const Key = 'Writing the sheets of the workbook: a long sentence that does not fit into the row of the list and is cut there';

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: довге повідомлення не розсуває таблицю', () => {
  it('повідомлення обрізається з повним текстом у title, кнопок дій у рядку немає', async () => {
    vi.stubGlobal(
      'fetch',
      // S-2 (`D-496`): the page reads the `/api/v1/me` profile (right `System.RunJob`, job ownership).
      vi.fn(async (input: RequestInfo | URL) =>
        new Response(
          JSON.stringify(String(input).endsWith('/api/v1/me') ? { userId: 7, userName: 'tester', permissions: ['System.ViewHealth'], denies: [], grants: {}, isSimulation: false, language: 'uk', mustChangePassword: false } : [
            { jobCode: 'Ecr.Application.Ports.IExcelExportJob', jobId: 'job-1', percent: 40, state: 'Running', message: Key, startedAt: '2026-09-19T09:00:00Z', updatedAt: '2026-09-19T09:10:00Z' },
          ]),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        ),
      ),
    );

    render(
      <MantineProvider>
        <MemoryRouter initialEntries={['/admin/jobs']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <JobsPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    const message = await screen.findByText(Key);

    // ⛔ Mutation «return the bare `job.message`» — neither truncation nor `title`.
    expect(message.classList.contains('ecr-ellipsis')).toBe(true);
    expect(message.getAttribute('title')).toBe(Key);
    // ✎ UI-28: «Watch» and other actions moved to the drawer — the row has only the
    // job name button, which opens the drawer.
    const row = message.closest('tr') as HTMLElement;
    expect(Array.from(row.querySelectorAll('button')).map((node) => node.textContent)).toEqual([
      '⟦jobs.kind.excelExport⟧',
    ]);
  });
});
