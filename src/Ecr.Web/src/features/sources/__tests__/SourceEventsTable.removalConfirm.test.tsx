import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { SourceEventsTable } from '@/features/sources/SourceEventsTable';
import { testTheme } from '@/test/render';

/**
 * D-464: a sync run did not delete events that disappeared from PI beyond the limit (`eventRemovalBlocked` of the finished job): the person
 * sees how many and what the limit is, and "Confirm removal" after the dialog enqueues a sync with `?confirmRemoval=true`.
 * Without `Integration.Manage` (`canManage = false`) there is no action.
 */
configure({ asyncUtilTimeout: 10_000 });

const Events = '/api/v1/sources/42/source-events';

const posts: string[] = [];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function serve(more: Record<string, unknown> = {}): void {
  posts.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const method = init?.method ?? 'GET';

      if (url.pathname === Events && method === 'GET') return json({ items: [], nextCursor: null, totalCount: 0 });
      if (url.pathname === `${Events}/sync` && method === 'POST') {
        const body = typeof init?.body === 'string' ? init.body : '';
        posts.push(body);
        return json({ jobId: body.includes('confirmRemovals') ? 'sync-2' : 'sync-1' }, 202);
      }
      if (url.pathname === '/api/v1/jobs/sync-1') {
        return json({
          jobId: 'sync-1',
          state: 'Succeeded',
          eventRemovalBlocked: {
            maps: 1,
            candidates: 57,
            limit: 30,
            linked: 150,
            perMap: [{ mapId: 7, candidates: 57, rows: 'Ab3dE9_x' }],
            ...more,
          },
        });
      }
      if (url.pathname === '/api/v1/jobs/sync-2') return json({ jobId: 'sync-2', state: 'Running' });

      return json(null);
    }),
  );
}

function renderTable(canManage: boolean): void {
  render(
    <MantineProvider theme={testTheme}>
      <Notifications />
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <SourceEventsTable
            sourceEntityId={42}
            maps={[]}
            documents={[]}
            canManage={canManage}
            onCreateMap={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  notifications.clean();
  vi.unstubAllGlobals();
});

describe('SourceEventsTable — ліміт масового видалення (D-464)', () => {
  it('показує лічильники і після підтвердження ставить синк із показаними блоками', async () => {
    serve();
    renderTable(true);

    fireEvent.click(document.querySelector('[data-source-events-sync]')!);

    const banner = await screen.findByTestId('source-events-removal-blocked');
    expect(banner.textContent).toContain('57');
    expect(banner.textContent).toContain('30');
    expect(banner.textContent).toContain('150');
    expect(banner.textContent).not.toContain('removalChanged');
    expect(posts).toEqual(['']);

    fireEvent.click(screen.getByRole('button', { name: /removalConfirmAction|Confirm removal/ }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(
      Array.from(dialog.querySelectorAll('button')).find((b) =>
        /removalConfirmVerb|Remove missing events/.test(b.textContent ?? ''),
      )!,
    );

    // ✎ Audit 31.10 (G3): the body carries exactly what was shown: mapping 7, 57 candidates, and which rows (F373).
    await waitFor(() =>
      expect(posts).toEqual(['', JSON.stringify({ confirmRemovals: [{ mapId: 7, candidates: 57, rows: 'Ab3dE9_x' }] })]),
    );
    await waitFor(() => expect(screen.queryByTestId('source-events-removal-blocked')).toBeNull());
  });

  it('F373: says why a removal that was confirmed is asked again', async () => {
    serve({ changed: true });
    renderTable(true);

    fireEvent.click(document.querySelector('[data-source-events-sync]')!);

    const banner = await screen.findByTestId('source-events-removal-blocked');
    expect(banner.textContent).toContain('sourceEvents.removalChanged');
    expect(banner.textContent).toContain('57');
    expect(banner.textContent).not.toContain('removalMore');
  });

  it.each([
    ['withoutRows', 'removalWithoutRows'],
    ['notConfirmed', 'removalNotConfirmed'],
  ])('F373: names the other reasons too: %s', async (flag, key) => {
    serve({ [flag]: true });
    renderTable(true);

    fireEvent.click(document.querySelector('[data-source-events-sync]')!);

    const banner = await screen.findByTestId('source-events-removal-blocked');
    expect(banner.textContent).toContain(`sourceEvents.${key}`);
    expect(banner.textContent).not.toContain('removalChanged');
  });

  it('F373: the summary names one mapping of four: says how many follow, and the button counts only what it confirms', async () => {
    serve({ maps: 4, candidates: 200 });
    renderTable(true);

    fireEvent.click(document.querySelector('[data-source-events-sync]')!);

    const banner = await screen.findByTestId('source-events-removal-blocked');
    expect(banner.textContent).toContain('sourceEvents.removalMore');
    expect(banner.textContent).toContain('200');
    expect(screen.getByRole('button', { name: /removalConfirmAction|Confirm removal/ }).textContent).not.toContain('200');
  });
});
