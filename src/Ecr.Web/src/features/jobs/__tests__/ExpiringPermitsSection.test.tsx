import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { EndingSoonDays } from '@/features/permits/list/permitsListModel';
import { makePermit } from '@/features/permits/list/__tests__/permitFixture';
import { ExpiringPermitsSection, expiringPermits } from '@/features/jobs/ExpiringPermitsSection';

/**
 * AC-22: the "Permits ending soon" block in "My tasks" — permits within the `EndingSoonDays` window (the same as "Ends in N days"
 * on the Permits page), nearest on top, with a link to the permit; without the `Registry.View` right there is no request.
 * Mutation: replace `isEndingSoon` with your own threshold or remove the `mayView` condition in `enabled` — the test goes red.
 */

const session = { permissions: ['Registry.View'] as string[] };

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: session.permissions, isSimulation: false } }),
}));

const calls: string[] = [];

const permits = [
  makePermit(1, { number: 'FAR-AWAY', endsInDays: 300 }),
  makePermit(2, { number: 'KZ-34', endsInDays: 34 }),
  makePermit(3, { number: 'KZ-10', endsInDays: 10 }),
  makePermit(4, { number: 'EDGE', endsInDays: EndingSoonDays }),
  makePermit(5, { number: 'DRAFT', status: 'Draft', endsInDays: 5 }),
];

function show(onNavigate?: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url;
      calls.push(url);

      return Promise.resolve(
        new Response(JSON.stringify({ items: permits, nextCursor: null }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <ExpiringPermitsSection opened onNavigate={onNavigate} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

beforeEach(() => {
  session.permissions = ['Registry.View'];
  calls.length = 0;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('ExpiringPermitsSection (AC-22)', () => {
  it('вікно — EndingSoonDays, лише чинні, найближчі зверху', () => {
    expect(expiringPermits(permits).map((p) => p.number)).toEqual(['KZ-10', 'KZ-34', 'EDGE']);
    expect(expiringPermits(undefined)).toEqual([]);
  });

  it('нагадує з посиланням на дозвіл; клік закриває шухляду', async () => {
    const onNavigate = vi.fn();
    show(onNavigate);

    await waitFor(() => expect(document.querySelectorAll('[data-expiring-permit]')).toHaveLength(3));
    const first = document.querySelector('[data-expiring-permit="3"] a');
    expect(first?.getAttribute('href')).toBe('/admin/permits/3');
    expect(document.querySelector('[data-testid="my-tasks-permits"]')?.textContent).toContain('⟦myTasks.permits.title⟧');

    fireEvent.click(first as HTMLElement);
    expect(onNavigate).toHaveBeenCalled();
  });

  it('без права Registry.View — ні блоку, ні запиту', async () => {
    session.permissions = [];
    show();

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(calls).toEqual([]);
    expect(document.querySelector('[data-testid="my-tasks-permits"]')).toBeNull();
  });
});
