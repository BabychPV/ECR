import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourcesPage } from '@/pages/admin/SourcesPage';

/**
 * Audit 2026-09-16, §10.8: ONE shared `useMutation` for the whole list of rows
 * drove the «loading» state for all rows at once.
 *
 * ⛔ `loading={collect.isPending}` stands in EVERY table row, and
 * `collect` is one mutation for the whole page. So collecting ONE source showed
 * a spinner on all «Collect» buttons and — via `disabled: disabled || loading`
 * (`Button.mjs` of Mantine) — blocked collecting the rest of the sources, although there is no technical
 * reason to serialize them: each collection is a separate background job with its own
 * `jobId`.
 *
 * ⚠ The request deliberately stays in flight until the test finishes it: it is exactly in
 * this window that you can see whose buttons are spinning.
 */
const sources = [
  {
    id: 1,
    code: 'FLD-1',
    displayName: 'Field weather feed',
    entityPath: null,
    isActive: true,
    lastRun: null,
    oldestGap: null,
    dataSourceCode: 'FIELD',
    dataSourceId: 5,
    transport: 'Rest',
  },
  {
    id: 2,
    code: 'FLD-2',
    displayName: 'Stack analyzer',
    entityPath: null,
    isActive: true,
    lastRun: null,
    oldestGap: null,
    dataSourceCode: 'FIELD',
    dataSourceId: 5,
    transport: 'Rest',
  },
];

let settleCollect: (() => void) | null = null;

function mockFetch(): void {
  settleCollect = null;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/collect')) {
        return new Promise<Response>((resolve) => {
          settleCollect = () =>
            resolve(
              new Response(JSON.stringify({ jobId: 'job-1' }), {
                status: 202,
                headers: { 'Content-Type': 'application/json' },
              }),
            );
        });
      }

      if (url.includes('/api/v1/me')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              denies: [],
              grants: {},
              isSimulation: false,
              language: 'en',
              mustChangePassword: false,
              permissions: ['Integration.Manage'],
              simulatedForUserId: null,
              userId: 1,
              userName: 'tester',
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }

      if (url.includes('/api/v1/data-sources')) {
        return Promise.resolve(
          new Response(JSON.stringify([]), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (url.includes('/api/v1/sources')) {
        return Promise.resolve(
          new Response(JSON.stringify(sources), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      return Promise.resolve(new Response(JSON.stringify(null), { status: 200 }));
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <SourcesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** The «Collect» button in the row of a named source. */
function collectButtonOf(displayName: string): HTMLButtonElement {
  const row = screen.getByText(displayName).closest('tr');
  expect(row, `рядок джерела «${displayName}»`).not.toBeNull();

  const button = row?.querySelector('button');
  expect(button, `кнопка збору в рядку «${displayName}»`).not.toBeNull();

  return button as HTMLButtonElement;
}

afterEach(() => {
  vi.unstubAllGlobals();
  settleCollect = null;
});

describe('SourcesPage: «завантаження» належить рядку, а не сторінці (§10.8)', () => {
  it('збір одного джерела не блокує збір сусіднього', async () => {
    mockFetch();
    show();

    await screen.findByText('Field weather feed');

    fireEvent.click(collectButtonOf('Field weather feed'));

    // Its own button really spins and is disabled.
    await waitFor(() => expect(collectButtonOf('Field weather feed').disabled).toBe(true));

    // ⛔ Mutation proof (RED before the fix): `loading={collect.isPending}` stood in
    // EVERY row, so the button of the neighbouring source also spun and was
    // disabled — collecting the second source became unavailable for no
    // reason.
    expect(collectButtonOf('Stack analyzer').disabled).toBe(false);
    expect(collectButtonOf('Stack analyzer').getAttribute('data-loading')).toBeNull();

    settleCollect?.();

    await waitFor(() => expect(collectButtonOf('Field weather feed').disabled).toBe(false));
  });
});
