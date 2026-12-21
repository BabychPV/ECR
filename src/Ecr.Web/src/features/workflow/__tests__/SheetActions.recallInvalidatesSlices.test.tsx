import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * AN-28 / L8-02: after Recall/Return/Reopen the grid stayed grey until F5.
 *
 * Cause: `refresh` invalidated only `['document', id, period]`, while
 * `cellPermissions` (EditRules.CanEdit -> DocumentSubmitted) live in the slice
 * `['table-slice', tableInstanceId, period]` with `staleTime` 5 min and no
 * `refetchOnWindowFocus`. A sheet state transition must invalidate the slices of THIS
 * sheet (and only it - CL-02).
 */

const CurrentUser = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) return json(CurrentUser);
      if (url.includes('/recall') && init?.method === 'POST') return new Response(null, { status: 204 });
      if (url.includes('/recall?')) return json({ canRecall: true });

      return json({});
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('AN-28 L8-02: Recall інвалідує зрізи аркуша', () => {
  it('після Recall зріз цього аркуша позначений застарілим', async () => {
    mockFetch();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    // Table 7 - sheet 42 (the one being recalled); table 8 - another sheet.
    client.setQueryData(['document-tables', 1, 202601], [
      { tableInstanceId: 7, sheetDefId: 42 },
      { tableInstanceId: 8, sheetDefId: 43 },
    ]);
    client.setQueryData(['table-slice', 7, 202601], { cellPermissions: {} });
    client.setQueryData(['table-slice', 8, 202601], { cellPermissions: {} });

    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Submitted" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /recall\W?$/i }));
    fireEvent.change(await screen.findByRole('textbox'), { target: { value: 'wrong month' } });
    fireEvent.click(screen.getAllByRole('button', { name: /recall\W?$/i }).at(-1) as HTMLElement);

    await waitFor(() => {
      expect(client.getQueryState(['table-slice', 7, 202601])?.isInvalidated).toBe(true);
    });
  });
});
