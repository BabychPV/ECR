import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { OrphanedAssignmentsBanner } from '@/pages/admin/OrphanedAssignmentsBanner';

const shown = vi.hoisted(() => ({ done: vi.fn(), error: vi.fn() }));

vi.mock('@/shared/ui/notify', () => ({ showDone: shown.done, showApiError: shown.error }));

/**
 * ✎ access-gaps AC-19: "System status" — the number of assignments with a disabled issuer and bulk re-binding to owners.
 * Zero — no banner; the action is `POST …/reassign`, after it the list is re-read.
 */
function serve(count: () => number, calls: string[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      calls.push(`${init?.method ?? 'GET'} ${url}`);
      const body = url.endsWith('/reassign')
        ? { reassigned: 2, skippedOwnerInactive: 1, remaining: 1, skippedChanged: 1 }
        : { count: count(), items: [] };
      return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <OrphanedAssignmentsBanner />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  shown.done.mockReset();
});

describe('OrphanedAssignmentsBanner', () => {
  it('нуль — банера немає', async () => {
    const calls: string[] = [];
    serve(() => 0, calls);
    show();
    await waitFor(() => expect(calls.length).toBeGreaterThan(0));
    expect(screen.queryByTestId('health-orphaned-assignments')).toBeNull();
  });

  it('є сироти — банер із кількістю; дія переприв’язує й перечитує перелік', async () => {
    const calls: string[] = [];
    let count = 3;
    serve(() => count, calls);
    show();
    expect(await screen.findByTestId('health-orphaned-assignments')).toBeDefined();
    expect(screen.getByText(/health\.orphanedAssignments\.title/)).toBeDefined();

    count = 1;
    fireEvent.click(screen.getByRole('button', { name: /health\.orphanedAssignments\.reassign/ }));
    await waitFor(() => expect(shown.done).toHaveBeenCalledTimes(1));
    expect(calls.filter((c) => c.startsWith('POST ') && c.endsWith('/api/v1/health/orphaned-edit-assignments/reassign'))).toHaveLength(1);
    await waitFor(() => expect(calls.filter((c) => c === 'GET /api/v1/health/orphaned-edit-assignments')).toHaveLength(2));
  });
});
