import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { StaleDocumentsSection } from '@/features/jobs/StaleDocumentsSection';

/**
 * The "Needs recalculation" block: the request goes only for open periods, `staleBy=me`, the link carries `periodKey`.
 * Mutation: remove `staleBy: 'me'` in `useStaleDocuments.ts` or `periodKey` in `staleDocumentHref` - the test is red.
 */

const calls: string[] = [];

/** How many projects there are, how many open months each has, and whether a month has more documents than one page. */
const size = { projects: 1, months: 1, documents: 1, more: false };

function respond(url: string): unknown {
  if (/^\/api\/v1\/projects\/\d+\/periods/.test(url) && size.months > 1) {
    return { periods: Array.from({ length: size.months }, (_, i) => ({ periodKey: 202601 + i, state: 'Open', isCurrent: false })) };
  }
  if (/^\/api\/v1\/projects\/\d+\/periods/.test(url)) {
    return {
      periods: [
        { periodKey: 202609, state: 'Closed', isCurrent: false },
        { periodKey: 202610, state: 'Open', isCurrent: true },
      ],
    };
  }
  if (url.startsWith('/api/v1/projects')) {
    return { items: Array.from({ length: size.projects }, (_, i) => ({ id: 7 + i })), nextCursor: null, totalCount: size.projects };
  }
  if (url.startsWith('/api/v1/documents')) {
    return {
      items: [{ id: 5, businessKey: 'AIR-2026-10', resultsStale: true, resultsStaleSince: '2026-10-07T09:30:00Z' }].slice(0, size.documents),
      nextCursor: size.more ? '5' : null,
      totalCount: 1,
    };
  }

  return {};
}

function show(opened: boolean, onNavigate?: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url;
      calls.push(url);

      return Promise.resolve(
        new Response(JSON.stringify(respond(url)), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <StaleDocumentsSection opened={opened} onNavigate={onNavigate} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  calls.length = 0;
  Object.assign(size, { projects: 1, months: 1, documents: 1, more: false });
  vi.unstubAllGlobals();
});

describe('StaleDocumentsSection', () => {
  it('показує документ зі застарілими результатами з посиланням на його період', async () => {
    show(true);

    const section = await screen.findByTestId('my-tasks-stale');
    expect(section.textContent).toContain('AIR-2026-10');
    expect(section.querySelector('a')?.getAttribute('href')).toBe('/documents/5?periodKey=202610&focusMonth=10');

    const listCalls = calls.filter((url) => url.includes('/documents'));
    expect(listCalls).toHaveLength(1);
    expect(listCalls[0]).toContain('periodKey=202610');
    expect(listCalls[0]).toContain('resultsStale=true');
    expect(listCalls[0]).toContain('staleBy=me');
  });

  it('names the projects and months it did not look at, also when nothing was found, and reads no more for it', async () => {
    Object.assign(size, { projects: 21, months: 4, documents: 0 });
    show(true);

    const section = await screen.findByTestId('my-tasks-stale');
    expect(section.textContent).toContain('jobs.staleDocuments.projectsPart (shown=20, total=21)');
    expect(section.textContent).toContain('jobs.staleDocuments.periodsPart (shown=3, total=4)');
    expect(calls.filter((url) => url.includes('/periods'))).toHaveLength(20);
    expect(calls.filter((url) => url.includes('/documents'))).toHaveLength(3);
  });

  it('says that a month has more documents than are listed; a whole list says nothing', async () => {
    Object.assign(size, { more: true });
    show(true);
    expect((await screen.findByTestId('my-tasks-stale')).textContent).toContain('common.shownSoFar (shown=1)');

    cleanup();
    Object.assign(size, { projects: 20, months: 3, more: false });
    show(true);
    expect((await screen.findByTestId('my-tasks-stale')).querySelector('[data-list-part]')).toBeNull();
  });

  it('клік «Open» викликає onNavigate (шухляда закривається при переході)', async () => {
    const onNavigate = vi.fn();
    show(true, onNavigate);

    const section = await screen.findByTestId('my-tasks-stale');
    fireEvent.click(section.querySelector('a') as HTMLElement);

    expect(onNavigate).toHaveBeenCalledTimes(1);
  });

  it('поки шухляда закрита, жодного запиту', async () => {
    show(false);

    await waitFor(() => expect(screen.queryByTestId('my-tasks-stale')).toBeNull());
    expect(calls).toHaveLength(0);
  });
});
