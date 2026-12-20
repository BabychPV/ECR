import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * `X-04`: the job card on `/admin/jobs?id=…` showed the raw `error`
 * (server `ex.Message` — «Violation of PRIMARY KEY…» or a Ukrainian sentence)
 * as a visible line UNDER the localized `JobFailure` reason. So one failure
 * — twice, and the second time in a foreign language.
 *
 * ⚠ The raw text does not disappear — it is under the collapsed «technical details»: the screen
 * opens only with `System.ViewHealth`, and an administrator investigating
 * a failure needs to copy it.
 */

const Raw = 'Violation of PRIMARY KEY constraint PK_CellValue. Cannot insert duplicate key.';

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/jobs/job-7')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              jobId: 'job-7',
              state: 'Failed',
              percent: 30,
              message: null,
              error: Raw,
              errorCode: 'ECR-PRD-0409',
              correlationId: 'cid-7',
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }

      // S-2 (`D-496`): the page reads the `/api/v1/me` profile (right `System.RunJob`, job ownership).
      const me = { userId: 7, userName: 'tester', permissions: ['System.ViewHealth'], denies: [], grants: {}, isSimulation: false, language: 'uk', mustChangePassword: false };

      return Promise.resolve(
        new Response(JSON.stringify(url.endsWith('/api/v1/me') ? me : []), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: сирий текст провалу задачі', () => {
  it('причина — з каталогу; сирий текст лише всередині згорнутих подробиць', async () => {
    mockFetch();

    render(
      <MantineProvider>
        <MemoryRouter initialEntries={['/admin/jobs?id=job-7']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <JobsPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    // Localized reason (`JobFailure`: code → catalog).
    await waitFor(() => expect(screen.getByText('⟦err.ECR-PRD-0409⟧')).toBeTruthy());

    const raw = screen.getByText(Raw);

    /*
     * ⛔ Main assertion. Mutation «return `<Text>{status.error}</Text>`»
     * leaves the raw string OUTSIDE `<details>` — and `closest` gives `null`.
     */
    const details = raw.closest('details');
    expect(details).not.toBeNull();
    expect(details?.open).toBe(false);
    expect(details?.querySelector('summary')?.textContent).toBe('⟦common.technicalDetails⟧');
  });
});
