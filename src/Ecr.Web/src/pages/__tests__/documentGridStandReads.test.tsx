import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import { ensureRows, findLoadedRow } from '@/features/grid/paging/pageCache';

const page = window as unknown as { __standFetchInstalled?: boolean; __standUnanswered?: string[] };

/** The page puts its server over `fetch` once per window. Left from the test before, the flag gives the next one no server (shuffle, seed 32727). */
const noStandServer = () => {
  vi.unstubAllGlobals();
  page.__standFetchInstalled = false;
  page.__standUnanswered = [];
};
beforeEach(noStandServer);
afterEach(noStandServer);

/**
 * The stand page of the grid is its own server. A read it does not answer goes to the real API of the e2e stand, comes back as 401 and takes
 * the page to the login: the specs then say only «no cell of the grid» (run 51622559056, the read of lost references).
 */
it('a long table on the stand page: every read of the grid is answered by the page', { timeout: 60_000 }, async () => {
  window.history.replaceState(null, '', '/_key-commit-gate/document?head=rows');
  const unanswered: string[] = [];
  vi.stubGlobal('fetch', async (input: RequestInfo | URL) => {
    unanswered.push(input instanceof Request ? input.url : String(input));

    return new Response('{}', { status: 404, headers: { 'Content-Type': 'application/json' } });
  });
  const { DocumentGridGateStandPage } = await import('../DocumentGridGateStandPage');
  const client = new QueryClient();
  const { unmount } = render(
    <MantineProvider><QueryClientProvider client={client}><MemoryRouter><DocumentGridGateStandPage /></MemoryRouter></QueryClientProvider></MantineProvider>,
  );

  // The first page is there and the next one has come (2.5 s): what a table with grey rows asks for has been asked.
  const pages = () => client.getQueryCache().getAll().filter((query) => query.queryKey[3] === 'page' && query.state.status === 'success').length;
  await waitFor(() => expect(pages()).toBeGreaterThan(1), { timeout: 30_000 });
  await waitFor(() => expect(client.getQueryState(queryKeys.slices.lostRows(9_001, 202_609))?.fetchStatus).toBe('idle'), { timeout: 10_000 });

  expect(unanswered).toEqual([]);
  expect(client.getQueryState(queryKeys.slices.lostRows(9_001, 202_609))?.status).toBe('success');
  unmount();

  // One that is missing here is named and does not lead to the login; what the real API answers (texts) comes through.
  const login = new Response('{}', { status: 401 });
  vi.stubGlobal('fetch', async (input: string) => (input.includes('missing') ? login : new Response('{"a":1}', { status: 200 })));
  page.__standFetchInstalled = false;
  render(<MantineProvider><QueryClientProvider client={new QueryClient()}><MemoryRouter><DocumentGridGateStandPage /></MemoryRouter></QueryClientProvider></MantineProvider>).unmount();
  page.__standUnanswered = [];
  expect((await window.fetch('/api/v1/missing')).status).toBe(404);
  expect(page.__standUnanswered).toEqual(['GET /api/v1/missing']);
  expect(await (await window.fetch('/api/v1/texts')).json()).toEqual({ a: 1 });
});

/** Run 52880508267: a save that met the refresh after a recalculation read its row by key, and the page had no answer for it. */
it('a small table on the stand page: a stale row is read by its key, and the loaded page stays', { timeout: 60_000 }, async () => {
  window.history.replaceState(null, '', '/_key-commit-gate/document?calc=1');
  vi.stubGlobal('fetch', async () => new Response('{}', { status: 401 }));
  const { DocumentGridGateStandPage } = await import('../DocumentGridGateStandPage');
  const client = new QueryClient();
  const at = { tableInstanceId: 9_001, periodKey: 202_609 };
  const { unmount } = render(
    <MantineProvider><QueryClientProvider client={client}><MemoryRouter><DocumentGridGateStandPage /></MemoryRouter></QueryClientProvider></MantineProvider>,
  );
  await waitFor(() => expect(findLoadedRow(client, at, 'R8')).toBeDefined(), { timeout: 30_000 });
  const frame = client.getQueryData(queryKeys.slices.frame(9_001, 202_609));

  await client.invalidateQueries({ queryKey: queryKeys.slices.one(9_001, 202_609), refetchType: 'none' });
  expect(findLoadedRow(client, at, 'R2', true)).toBeUndefined();
  await ensureRows(client, 9_001, at, ['R2']);

  expect(page.__standUnanswered).toEqual([]);
  expect(findLoadedRow(client, at, 'R2', true)?.row.cells['CODE']).toBe('R2');
  expect(findLoadedRow(client, at, 'R3', true)).toBeUndefined();
  expect(findLoadedRow(client, at, 'R8')).toBeDefined();
  expect(client.getQueryData(queryKeys.slices.frame(9_001, 202_609))).toBe(frame);
  unmount();
});
