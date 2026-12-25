import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';
import { openDrawerOf } from './jobsTestKit';

/** The finished export keeps the id of its file in the message (the client fetches the file by it): a tester read 32 characters there. */
const FileId = '02df27c667a74410b463b142ae6bedbf';

function serve(jobId: string): void {
  const job = {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob', jobId, percent: 100, state: 'Succeeded', message: FileId,
    error: null, startedAt: '2026-09-19T09:00:00Z', updatedAt: '2026-09-19T09:10:00Z',
  };
  const me = {
    userId: 7, userName: 'tester', permissions: ['System.ViewHealth'], denies: [], grants: {}, isSimulation: false,
    language: 'en', mustChangePassword: false,
  };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    const body = url.endsWith('/api/v1/me') ? me : url.includes(`/jobs/${jobId}`) ? job : [job];
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Jobs: the id of an export file is not a message for a person', () => {
  it.each(['IExcelExportJob-3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09', 'job-1'])('%s: the list and the drawer say it in words', async (jobId) => {
    serve(jobId);
    render(
      <MantineProvider>
        <MemoryRouter initialEntries={['/admin/jobs']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <JobsPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    await openDrawerOf('Succeeded');
    await waitFor(() => expect(document.querySelector('[data-job-detail]')).not.toBeNull());

    expect(document.body.textContent).not.toContain(FileId);
    expect(document.querySelector('[data-job-message]')?.textContent).toContain('⟦jobs.exportReady⟧');
    expect(document.querySelector('[data-job-detail]')?.textContent).toContain('⟦jobs.exportReady⟧');
  });
});
