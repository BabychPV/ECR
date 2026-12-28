import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, waitFor } from '@testing-library/react';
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

const session = { permissions: [] as string[], grants: {} as Record<string, string>, isSimulation: false };

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { ...session } }),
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

function show(answer: unknown, options: { status?: number; onNavigate?: () => void } = {}): QueryClient {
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
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <ExpiringPermitsSection opened onNavigate={options.onNavigate} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

const block = (): Element | null => document.querySelector('[data-testid="my-tasks-permits"]');

beforeEach(() => {
  session.permissions = ['Registry.View', 'Registry.EditData'];
  session.grants = {};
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
    expect(cards[0]).toContain('⟦myTasks.permits.ended.other (count=12)⟧');
    expect(cards[1]).toContain('⟦myTasks.permits.endedToday⟧');
    expect(cards[2]).toContain('⟦myTasks.permits.endsIn.other (count=10)⟧');
    expect(cards[2]).toContain('Air emissions');
    expect(document.querySelectorAll('[data-permit-ended]')).toHaveLength(2);
    expect(block()?.querySelector('[data-section-count]')?.textContent).toBe('3');
    expect(block()?.querySelector('[data-list-part]')).toBeNull();
  });

  it('counts one day in the singular', async () => {
    show({ items: [task(1, 'KZ-A', -1), task(2, 'KZ-B', 1)], hasMore: false });

    await waitFor(() => expect(document.querySelectorAll('[data-expiring-permit]')).toHaveLength(2));
    const cards = [...document.querySelectorAll('[data-expiring-permit]')].map((card) => card.textContent);
    expect(cards[0]).toContain('⟦myTasks.permits.ended.one (count=1)⟧');
    expect(cards[1]).toContain('⟦myTasks.permits.endsIn.one (count=1)⟧');
  });

  it.each([
    ['a grant to write a registry', { 'Registry:7': 'Write' }, false, true],
    ['a wider grant on a registry', { 'Registry:7': 'Manage' }, false, true],
    ['a grant to read a registry', { 'Registry:7': 'Read' }, false, false],
    ['a grant to write a project', { 'Project:7': 'Write' }, false, false],
    ['a grant to write a registry, seen by a simulation', { 'Registry:7': 'Write' }, true, false],
  ])('without the right for all permits, but with %s', async (_, grants, isSimulation, asked) => {
    session.permissions = ['Registry.View'];
    session.grants = grants;
    session.isSimulation = isSimulation;
    show({ items: due, hasMore: false });

    if (asked) {
      await waitFor(() => expect(block()).not.toBeNull());
      expect(calls).toHaveLength(1);
    } else {
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(calls).toHaveLength(0);
      expect(block()).toBeNull();
    }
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
    await waitFor(() => expect(document.querySelector('[data-testid="my-tasks-permits-error"][role="alert"]')).not.toBeNull());
  });

  it('keeps the list under a notice when it could not be read again; a refusal takes it away (F322)', async () => {
    const client = show({ items: due, hasMore: false });
    await waitFor(() => expect(block()).not.toBeNull());
    const rows = (): number => document.querySelectorAll('[data-expiring-permit]').length;
    const notices = (): number => document.querySelectorAll('[data-not-read-again]').length;
    const failure = (): Element | null => document.querySelector('[data-testid="my-tasks-permits-error"]');
    expect(notices()).toBe(0);

    const fail = async (status: number): Promise<void> => {
      vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(new Response(
        JSON.stringify({ title: 'Ill', status, errorCode: 'ECR-SYS-0500', correlationId: 'c' }),
        { status, headers: { 'Content-Type': 'application/json' } },
      ))));
      await act(() => client.refetchQueries());
    };

    await fail(503);
    await waitFor(() => expect(notices()).toBe(1));
    expect(rows()).toBe(due.length);
    expect(failure()).toBeNull();

    await fail(403);
    await waitFor(() => expect(failure()).not.toBeNull());
    expect(rows()).toBe(0);
    expect(notices()).toBe(0);
  });

  it('leaves the mark of the Permits page at 120 days', () => {
    expect(EndingSoonDays).toBe(120);
  });
});
