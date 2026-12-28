import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { EndingSoonDays } from '@/features/permits/list/permitsListModel';
import { ExpiringPermitsSection } from '@/features/jobs/ExpiringPermitsSection';

/**
 * F295: "Permits to renew" in "My tasks" - only for who may change permits (nobody else sends the request), in the order of the server, the
 * ended ones named as ended.
 */

const session = { permissions: [] as string[], isSimulation: false };

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: session.permissions, isSimulation: session.isSimulation } }),
}));

const calls: string[] = [];

const task = (id: number, number: string, endsInDays: number) => ({
  id,
  number,
  typeCode: 'AIR',
  typeNameL10n: { en: 'Air emissions' },
  endsOn: '2027-01-10',
  endsInDays,
});

const due = [task(4, 'KZ-ENDED', -12), task(5, 'KZ-TODAY', 0), task(3, 'KZ-10', 10)];

function show(answer: unknown, options: { status?: number; onNavigate?: () => void } = {}): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      calls.push(typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url);

      return Promise.resolve(
        new Response(JSON.stringify(answer), {
          status: options.status ?? 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <ExpiringPermitsSection opened onNavigate={options.onNavigate} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const block = (): Element | null => document.querySelector('[data-testid="my-tasks-permits"]');

beforeEach(() => {
  session.permissions = ['Registry.View', 'Registry.EditData'];
  session.isSimulation = false;
  calls.length = 0;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('ExpiringPermitsSection (F295)', () => {
  it.each([
    ['who may only view permits', ['Registry.View'], false],
    ['who can not open the page of a permit', ['Registry.EditData'], false],
    ['a simulation, which only reads', ['Registry.View', 'Registry.EditData'], true],
  ])('shows nothing and sends nothing for %s', async (_name, permissions, isSimulation) => {
    session.permissions = permissions;
    session.isSimulation = isSimulation;
    show({ items: due, hasMore: false });

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(calls).toEqual([]);
    expect(block()).toBeNull();
  });

  it('asks the server for the tasks and keeps its order; the ended ones say so', async () => {
    show({ items: due, hasMore: false });

    await waitFor(() => expect(document.querySelectorAll('[data-expiring-permit]')).toHaveLength(3));
    expect(calls).toEqual(['/api/v1/me/permit-tasks?limit=50']);
    const cards = [...document.querySelectorAll('[data-expiring-permit]')].map((card) => card.textContent);
    expect(cards[0]).toContain('KZ-ENDED');
    expect(cards[0]).toContain('⟦myTasks.permits.ended (days=12)⟧');
    expect(cards[1]).toContain('⟦myTasks.permits.endedToday⟧');
    expect(cards[2]).toContain('⟦permits.list.endsIn (days=10)⟧');
    expect(cards[2]).toContain('Air emissions');
    expect(document.querySelectorAll('[data-permit-ended]')).toHaveLength(2);
    expect(block()?.querySelector('[data-section-count]')?.textContent).toBe('3');
    expect(block()?.querySelector('[data-list-part]')).toBeNull();
  });

  it('leads to the permit and closes the drawer', async () => {
    const onNavigate = vi.fn();
    show({ items: due, hasMore: false }, { onNavigate });

    const link = await waitFor(() => {
      const found = document.querySelector('[data-expiring-permit="3"] a');
      expect(found).not.toBeNull();

      return found as HTMLElement;
    });
    expect(link.getAttribute('href')).toBe('/admin/permits/3');
    fireEvent.click(link);
    expect(onNavigate).toHaveBeenCalled();
  });

  it('says that only the first rows are shown', async () => {
    show({ items: due, hasMore: true });

    await waitFor(() => expect(block()?.querySelector('[data-section-count]')?.textContent).toBe('3+'));
    expect(block()?.querySelector('[data-list-part]')?.textContent).toBe('⟦myTasks.permits.part (count=3)⟧');
  });

  it('is absent when nothing is to be renewed, and tells about a failure', async () => {
    show({ items: [], hasMore: false });
    await waitFor(() => expect(calls).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(block()).toBeNull();
    cleanup();

    show({ title: 'failed' }, { status: 500 });
    await waitFor(() => expect(document.querySelector('[data-testid="my-tasks-permits-error"]')).not.toBeNull());
  });

  it('leaves the mark of the Permits page at 120 days', () => {
    expect(EndingSoonDays).toBe(120);
  });
});
