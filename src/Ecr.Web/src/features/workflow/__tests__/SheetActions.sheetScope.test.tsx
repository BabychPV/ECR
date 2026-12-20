import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * Q-331: parity directive with the old system, gap 2 (Q-327 → Q-331).
 * Before this package the "Recalculate" button on the sheet screen sent only
 * `periodKey` — the server recalculated the whole document regardless of which
 * sheet was open. The test proves with a MUTATION that the button now really
 * passes this sheet's `sheetDefId` in the request body.
 */

const CurrentUser = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
};

const SheetDefId = 42;

let recalculateBody: unknown = null;

function mockFetch(): void {
  recalculateBody = null;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(CurrentUser), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/recalculate')) {
        recalculateBody = init?.body ? JSON.parse(String(init.body)) : null;

        return new Response(JSON.stringify({ jobId: 'job-1' }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/jobs/')) {
        return new Response(
          JSON.stringify({ jobId: 'job-1', state: 'Running', percent: 10, message: null, error: null }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={SheetDefId} periodKey={202601} state="Draft" />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: кнопка «Перерахувати» звужує перерахунок до свого аркуша (Q-331)', () => {
  it('шле sheetDefId цього аркуша в тілі POST /documents/{id}/recalculate', async () => {
    mockFetch();

    show();

    const button = await screen.findByRole('button', { name: /recalculate/i });
    fireEvent.click(button);

    await waitFor(() => {
      expect(recalculateBody).not.toBeNull();
    });

    // ⛔ THE MAIN ASSERTION: the request body carries EXACTLY the sheet on whose screen
    // the button stands — not `undefined`, not some other one.
    expect(recalculateBody).toMatchObject({ periodKey: 202601, sheetDefId: SheetDefId });
  });
});
