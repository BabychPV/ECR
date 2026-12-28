import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import type { JSX } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { joinedError } from '@/shared/ui/failedRead';

/** F322: a new reading that fails must not take away the page and what has been typed into it; a refusal still does. */
let failures = 0;
const refusal = (status: number): EcrApiError => {
  failures += 1;
  return new EcrApiError({ title: 'Failed', status, errorCode: `HTTP-${String(status)}`, correlationId: `cid-${String(failures)}` });
};

type Answer = () => Promise<string[]>;
const ok = (...items: string[]): Answer => () => Promise.resolve(items);
const fails = (status: number): Answer => () => Promise.reject(refusal(status));
const never: Answer = () => new Promise(() => undefined);

const newClient = (): QueryClient => new QueryClient({ defaultOptions: { queries: { retry: false } } });

/** Two queries of one page; the second is as good as absent when `second` is not given. */
function Page({ first, second = ok('b') }: { readonly first: Answer; readonly second?: Answer }): JSX.Element {
  const a = useQuery({ queryKey: ['a'], queryFn: first });
  const b = useQuery({ queryKey: ['b'], queryFn: second });

  return (
    <AsyncBoundary
      isPending={a.isPending || b.isPending}
      error={joinedError(a, b)}
      // ⚠ As many callers write it: there is «data» also when nothing was read.
      data={a.data ?? []}
      isEmpty={(items) => items.length === 0}
      emptyTitle="Nothing here"
      onRetry={() => void a.refetch()}
    >
      {(items) => <label>{items.join()}<input /></label>}
    </AsyncBoundary>
  );
}

function show(first: Answer, second?: Answer, client = newClient()): { client: QueryClient; again: (next: Answer, nextB?: Answer) => Promise<void> } {
  const page = (a: Answer, b?: Answer): JSX.Element => (
    <MantineProvider>
      <QueryClientProvider client={client}><Page first={a} {...(b === undefined ? {} : { second: b })} /></QueryClientProvider>
    </MantineProvider>
  );
  const { rerender } = render(page(first, second));

  return {
    client,
    again: async (next, nextB = second) => {
      rerender(page(next, nextB));
      await act(() => client.refetchQueries());
    },
  };
}

const field = (): HTMLInputElement => screen.getByRole<HTMLInputElement>('textbox');
const notice = (): HTMLElement | null => document.querySelector('[data-not-read-again]');

async function typed(): Promise<void> {
  await screen.findByRole('textbox');
  fireEvent.change(field(), { target: { value: 'typed' } });
}

describe('AsyncBoundary: a new reading failed (F322)', () => {
  it.each([
    ['500', fails(500)],
    ['503', fails(503)],
    ['no connection', (() => Promise.reject(new TypeError('Failed to fetch'))) as Answer],
  ])('%s: the content and the typed text stay, the notice says since when it is', async (_, failure) => {
    const { again } = show(ok('a'));
    await typed();
    const before = field();
    await again(failure);

    await waitFor(() => expect(notice()).not.toBeNull());
    expect(field()).toBe(before);
    expect(field().value).toBe('typed');
    expect(within(notice() as HTMLElement).getByRole('alert').textContent).toContain('common.notReadAgain');
    expect(within(notice() as HTMLElement).getByRole('button')).toBeDefined();

    await again(ok('a'));
    await waitFor(() => expect(notice()).toBeNull());
    expect(field()).toBe(before);
    expect(field().value).toBe('typed');
  });

  it.each([400, 401, 403, 404, 409])('%i takes the place of the content as before', async (status) => {
    const { again } = show(ok('a'));
    await typed();
    await again(fails(status));

    await waitFor(() => expect(screen.queryByRole('textbox')).toBeNull());
    expect(notice()).toBeNull();
    expect(screen.getByRole('alert').textContent).toContain(`HTTP-${String(status)}`);
  });

  it('with nothing read before the error is not an empty page (A7-04)', async () => {
    show(fails(503));

    expect((await screen.findByRole('alert')).textContent).toContain('HTTP-503');
    expect(notice()).toBeNull();
    expect(screen.queryByText('Nothing here')).toBeNull();
  });

  it('is spoken once: the alert stays word for word while the polls go on failing', async () => {
    const { again } = show(ok('a'));
    await screen.findByRole('textbox');
    await again(fails(503));
    await waitFor(() => expect(notice()).not.toBeNull());
    const alert = screen.getByRole('alert');
    const said = alert.textContent;
    const changed = vi.fn();
    new MutationObserver(changed).observe(alert, { childList: true, characterData: true, subtree: true, attributes: true });
    const first = notice()?.textContent;
    await again(fails(503));

    // The correlation of the new failure is there, but outside the alert.
    await waitFor(() => expect(notice()?.textContent).not.toBe(first));
    expect(screen.getByRole('alert')).toBe(alert);
    expect(alert.textContent).toBe(said);
    expect(changed).not.toHaveBeenCalled();
  });

  it.each([
    ['was never read', fails(503)],
    ['is refused', fails(403)],
  ])('one of two queries fails for a while, the other %s: the content is not shown', async (_, other) => {
    const client = newClient();
    client.setQueryData(['a'], ['a']);
    if (_ === 'is refused') client.setQueryData(['b'], ['b']);
    const { again } = show(fails(500), other, client);
    await again(fails(500), other);

    expect((await screen.findByRole('alert')).textContent).toContain(_ === 'is refused' ? 'HTTP-403' : 'HTTP-503');
    expect(screen.queryByRole('textbox')).toBeNull();
    expect(notice()).toBeNull();
  });

  it('one of two queries fails for a while, the other is still being read: the page waits for it', async () => {
    const client = newClient();
    client.setQueryData(['a'], ['a'], { updatedAt: 1 });
    show(fails(500), never, client);

    await waitFor(() => expect(client.getQueryState(['a'])?.status).toBe('error'));
    expect(screen.queryByRole('textbox')).toBeNull();
    expect(screen.getByRole('status')).toBeDefined();
  });

  it('both fail for a while: the notice tells the time of the older data', () => {
    const [older, newer] = [new Error('older'), new Error('newer')];

    expect(joinedError({ error: newer, data: 1, dataUpdatedAt: 20 }, { error: older, data: 1, dataUpdatedAt: 10 })).toBe(older);
    expect(joinedError({ error: null, data: 1, dataUpdatedAt: 5 }, { error: newer, data: 1, dataUpdatedAt: 20 })).toBe(newer);
    expect(joinedError({ error: null, data: 1, dataUpdatedAt: 5 })).toBeNull();
  });
});
