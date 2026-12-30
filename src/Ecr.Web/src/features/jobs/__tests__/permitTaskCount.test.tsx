import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import type { JSX } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import * as tasks from '@/features/jobs/usePermitTasks';

/**
 * F354: the button in the header is on every page, and the exact search for permits to renew is expensive. Closed, it takes the short answer from the
 * memory of the server; what the drawer has read exactly wins over it.
 */

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: ['Registry.View', 'Registry.EditData'], grants: {}, isSimulation: false } }),
}));

const Exact = '/api/v1/me/permit-tasks?limit=50';
const Remembered = `${Exact}&counter=true`;

const calls: string[] = [];
/** How many permits each question finds; `held` keeps the answer from memory back. */
const server = { exact: 0, remembered: 0, partial: false, held: undefined as Promise<void> | undefined, heldExact: undefined as Promise<void> | undefined };

beforeEach(() => {
  calls.length = 0;
  Object.assign(server, { exact: 3, remembered: 5, partial: false, held: undefined, heldExact: undefined });
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      calls.push(url);
      const count = url === Exact ? server.exact : server.remembered;
      await (url === Exact ? server.heldExact : server.held);

      return new Response(
        JSON.stringify({ items: Array.from({ length: count }, (_, i) => ({ id: i + 1 })), hasMore: false, isPartial: url !== Exact && server.partial }),
        { status: 200, headers: { 'Content-Type': 'application/json' } },
      );
    }),
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function Button({ opened }: { readonly opened: boolean }): JSX.Element {
  return <i data-testid="button">{tasks.permitTaskItems(tasks.usePermitTaskCount(opened).data).length}</i>;
}

function Drawer(): JSX.Element {
  return <i data-testid="drawer">{tasks.permitTaskItems(tasks.usePermitTasks(true).query.data).length}</i>;
}

function mount(): { readonly client: QueryClient; readonly set: (opened: boolean) => void } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const page = (opened: boolean): JSX.Element => (
    <QueryClientProvider client={client}>
      <Button opened={opened} />
      {opened && <Drawer />}
    </QueryClientProvider>
  );
  const view = render(page(false));

  return { client, set: (opened) => view.rerender(page(opened)) };
}

const shows = (where: 'button' | 'drawer', count: number): Promise<void> =>
  waitFor(() => expect(screen.getByTestId(where).textContent).toBe(String(count)));
const settled = (): Promise<void> => act(() => new Promise<void>((resolve) => setTimeout(resolve, 30)));

describe('the count of permits to renew on the button (F354)', () => {
  it('closed, takes the answer from memory, by one request', async () => {
    mount();

    await shows('button', 5);
    await settled();
    expect(calls).toEqual([Remembered]);
  });

  it('opened, the drawer asks exactly, once, and the button shows that count, also after closing', async () => {
    const { set } = mount();
    await shows('button', 5);

    set(true);
    await shows('drawer', 3);
    await shows('button', 3);
    set(false);
    await settled();

    expect(screen.getByTestId('button').textContent).toBe('3');
    expect(calls).toEqual([Remembered, Exact]);
  });

  it('a part of the count is on the button and never in the drawer as the whole list', async () => {
    server.partial = true;
    let release = (): void => undefined;
    server.heldExact = new Promise((resolve) => (release = resolve));
    const { set } = mount();
    await shows('button', 5);

    set(true);
    await waitFor(() => expect(calls).toEqual([Remembered, Exact]));
    expect(screen.getByTestId('drawer').textContent).toBe('0');
    release();
    await shows('drawer', 3);
    await shows('button', 3);
  });

  it('asks again by itself while it knows a part only, and no more when it knows all', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      server.partial = true;
      mount();
      await shows('button', 5);

      Object.assign(server, { partial: false, remembered: 6 });
      await act(() => vi.advanceTimersByTimeAsync(31_000));
      await shows('button', 6);
      await act(() => vi.advanceTimersByTimeAsync(120_000));
      expect(calls).toEqual([Remembered, Remembered]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('an answer from memory that comes after the exact one does not replace it', async () => {
    let release = (): void => undefined;
    server.held = new Promise((resolve) => (release = resolve));
    const { set } = mount();
    await waitFor(() => expect(calls).toEqual([Remembered]));

    set(true);
    await shows('button', 3);
    release();
    await settled();

    expect(screen.getByTestId('button').textContent).toBe('3');
    expect(calls).toEqual([Remembered, Exact]);
  });

  it.each([
    ['with the drawer open', true],
    ['on the page of the permit, with the drawer closed', false],
  ])('after a permit was replaced %s, both are new, by one request, and the older count does not come back', async (_, opened) => {
    const { client, set } = mount();
    await shows('button', 5);
    set(true);
    await shows('button', 3);
    set(opened);
    await settled();
    calls.length = 0;

    server.exact = 2;
    await act(() => client.invalidateQueries({ queryKey: ['permits', 'list'] }));
    await shows('button', 2);
    await settled();
    expect(calls).toEqual([Exact]);

    set(!opened);
    set(true);
    expect(screen.getByTestId('drawer').textContent).toBe('2');
    set(false);
    await settled();
    expect(screen.getByTestId('button').textContent).toBe('2');
    expect(calls).not.toContain(Remembered);
  });

  it('a permit replaced while the answer from memory is on its way is not counted by it', async () => {
    let release = (): void => undefined;
    server.held = new Promise((resolve) => (release = resolve));
    const { client } = mount();
    await waitFor(() => expect(calls).toEqual([Remembered]));

    void client.invalidateQueries({ queryKey: ['permits', 'list'] });
    release();

    await shows('button', 3);
    expect(calls).toEqual([Remembered, Exact]);
  });

  it.each([
    ['the answer from memory', false],
    ['the exact answer', true],
  ])('%s of a request that was dropped by a change of a permit is not written later', async (_, opened) => {
    const { client, set } = mount();
    await shows('button', 5);
    set(opened);
    if (opened) await shows('button', 3);
    await settled();
    calls.length = 0;

    // A request is on its way beside a count that is shown already; it answers last, with what was true before the change.
    const inner = globalThis.fetch;
    const old = opened ? Exact : Remembered;
    let release = (): void => undefined;
    const held = new Promise<void>((resolve) => (release = resolve));
    let first = true;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      if (!first || String(input) !== old) return inner(input);
      first = false;
      const answer = await inner(input);
      await held;

      return answer;
    }));
    void client.refetchQueries({ queryKey: ['permits', 'list', 'tasks'], type: 'active' });
    await waitFor(() => expect(calls).toEqual([old]));

    server.exact = 2;
    await act(() => client.invalidateQueries({ queryKey: ['permits', 'list'] }));
    await shows('button', 2);
    release();
    await settled();

    expect(calls).toEqual([old, Exact]);
    expect(screen.getByTestId('button').textContent).toBe('2');
    expect(client.getQueryData<tasks.PermitTasks>(['permits', 'list', 'tasks'])?.items).toHaveLength(2);
  });
});
