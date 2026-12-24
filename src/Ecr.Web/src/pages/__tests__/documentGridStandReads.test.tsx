import { expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';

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
});
