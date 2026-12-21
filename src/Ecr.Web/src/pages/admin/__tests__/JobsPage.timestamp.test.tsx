import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';
import { formatDateTime } from '@/shared/format';

/**
 * `UI-07`: the job start moment is readable on screen and EXACT in the markup.
 *
 * ⛔ There must be TWO assertions, and neither proves anything alone:
 *
 *   1. the visible text does NOT equal the raw input. Without this, equality with
 *      `formatDateTime(...)` would stay green even on a component that formats
 *      nothing (`formatDateTime` does not return a raw ISO — but that must be
 *      said by a test, not taken on faith);
 *   2. `dateTime` equals EXACTLY the string the server returned. This is the half
 *      for the sake of which the objection in the `JobsPage` comment was lifted: the job list
 *      is reconciled against the audit log, and the moment must stay unambiguous.
 *
 * ⚠ The expected text is taken from `formatDateTime(...)` of the same module, and is not
 * written literally («Sep 19, 2026, 9:58 AM»). A literal string would be a test of
 * the ICU version in Node and the suite's language: it would turn red from a Node update
 * without anything being broken.
 */
const Started = '2026-09-19T09:58:00Z';

const jobs = [
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob#42',
    percent: 40,
    startedAt: Started,
    state: 'Running',
    updatedAt: '2026-09-19T10:00:00Z',
  },
];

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

/** Waits for the start moment in the markup and returns the element itself. */
async function moment(): Promise<HTMLTimeElement> {
  return await waitFor(() => {
    const node = document.querySelector('time');

    expect(node, 'момент старту не намальовано елементом <time>').not.toBeNull();

    return node as HTMLTimeElement;
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('JobsPage: момент старту — читабельний на екрані, точний у розмітці', () => {
  it('показує момент мовою набору, а не сирий рядок сервера', async () => {
    mockFetch();
    show();

    const node = await moment();

    // ⛔ First half: the user no longer sees the raw ISO.
    expect(node.textContent).not.toBe(Started);
    expect(node.textContent).not.toMatch(/T\d{2}:\d{2}/);
    expect(screen.queryByText(Started), 'сирий рядок лишився видимим текстом').toBeNull();

    expect(node.textContent).toBe(formatDateTime(Started));
  });

  it('точне значення лишилося в розмітці — доказ для звірки з журналом', async () => {
    mockFetch();
    show();

    const node = await moment();

    // ⛔ Second half: EXACTLY what the server returned, not «something similar».
    expect(node.getAttribute('datetime')).toBe(Started);
    expect(node.getAttribute('title')).toBe(Started);
  });
});
