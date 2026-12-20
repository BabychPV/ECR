import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * L9-37: «Run» in the dry-run dialog sent TWO runs on a double
 * click or repeated Enter. The spinner (`usePendingLoading`) turns on only after
 * 100 ms — before that the button is active, and the second click went into `simulate.mutate`.
 */

const methodology = {
  id: 1,
  code: 'M1',
  nameL10n: { values: { en: 'Test Methodology' } },
  versions: [
    {
      id: 10,
      versionNumber: 1,
      engine: 'Script',
      level: 'Standard',
      status: 'Draft',
      effectiveFrom: null,
      numericMode: 'Actual',
      traceLevel: 'None',
    },
  ],
};

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });

function mockFetch(): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);

    // ⚠ `endsWith`, NOT `includes`: `/api/v1/methodologies` contains `/api/v1/me`.
    if (url.endsWith('/api/v1/me')) {
      return json({
        denies: [],
        grants: {},
        isSimulation: false,
        language: 'en',
        mustChangePassword: false,
        permissions: ['Calculation.View'],
        simulatedForUserId: null,
        userId: 1,
        userName: 'tester',
      });
    }

    // The run is held «in flight» until the test ends.
    if (url.endsWith('/simulate') && init?.method === 'POST') return new Promise<Response>(() => {});

    if (url.includes('/api/v1/methodologies')) return json([methodology]);

    return json(null);
  });

  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologiesPage: подвійна відправка прогону без запису (L9-37)', () => {
  it('повторний клік «Run», поки прогін у польоті, другого запиту не шле', async () => {
    const fetchMock = mockFetch();
    show();

    // ✎ B-16: «Simulate» of the current version — in the «More» menu.
    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.moreActions⟧' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: '⟦methodologies.simulate⟧' }));
    const dialog = await screen.findByRole('dialog');
    const run = within(dialog).getByRole('button', { name: '⟦methodologies.run⟧' });

    fireEvent.click(run);

    // ⚠ The pause is shorter than the 100 ms of `usePendingLoading`: there is no spinner yet.
    await new Promise((resolve) => setTimeout(resolve, 10));
    fireEvent.click(run);
    await new Promise((resolve) => setTimeout(resolve, 10));

    // ⛔ Mutation «remove `if (simulate.isPending) return;`» — two POSTs, red.
    const simulateCalls = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/simulate'));
    expect(simulateCalls).toHaveLength(1);
  });
});
