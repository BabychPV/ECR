import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectRecalcBanner, bannerStorageKey } from '@/features/recalc/ProjectRecalcBanner';
import { testTheme } from '@/test/render';

/**
 * ✎ fg6 (human 08.11): the info panel is compact and collapsible; the collapsed state is remembered for the USER
 * (localStorage) and shows a summary on one line. Mutation: do not write `collapsed` to storage — the second render goes red.
 */
function serve(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      new Response(
        JSON.stringify([
          {
            jobId: 'P1',
            jobCode: 'Ecr.Application.Ports.IRecalculationJob',
            state: 'Succeeded',
            percent: 100,
            updatedAt: new Date().toISOString(),
            startedAt: new Date().toISOString(),
            documentId: null,
            projectId: 7,
            projectCode: 'LANDUI2026',
            effectiveState: 'FannedOut',
            fanOut: { total: 92, queued: 80, running: 4, succeeded: 8, failed: 0, skippedSheets: 1 },
          },
        ]),
        { status: 200, headers: { 'Content-Type': 'application/json' } },
      ),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['me'], { userId: 42, permissions: [], grants: {}, denies: [] });
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <ProjectRecalcBanner projectId={7} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  globalThis.localStorage?.clear();
});

describe('ProjectRecalcBanner: згортання пам\'ятається для користувача (fg6)', () => {
  it('згорнутий — один рядок підсумку без смуги; після перезавантаження лишається згорнутим', async () => {
    serve();
    show();

    const text = '⟦recalcProgress.running (project=LANDUI2026, done=8, total=92, documentCount=⟦recalcProgress.documentCount.other (count=92)⟧, skipped=1, failed=0)⟧';
    expect(await screen.findByText(text)).toBeTruthy();
    expect(screen.getByRole('progressbar')).toBeTruthy();

    await userEvent.setup().click(screen.getByRole('button', { name: '⟦recalcProgress.collapse⟧' }));

    expect(screen.queryByRole('progressbar')).toBeNull();
    expect(screen.getByText(text)).toBeTruthy();
    expect(globalThis.localStorage.getItem(bannerStorageKey(42, 'collapsed'))).toBe('1');

    cleanup();
    show();

    expect(await screen.findByText(text)).toBeTruthy();
    expect(screen.queryByRole('progressbar')).toBeNull();
    expect(screen.getByRole('button', { name: '⟦recalcProgress.expand⟧' })).toBeTruthy();
  });

  it('L1-3 (DOCUX BUG-5): згорнутий рядок — Dismiss видно й він працює (і під час виконання); після перезавантаження рядка немає', async () => {
    serve();
    show();

    await screen.findByRole('progressbar');
    await userEvent.setup().click(screen.getByRole('button', { name: '⟦recalcProgress.collapse⟧' }));

    const dismiss = screen.getByRole('button', { name: '⟦recalcProgress.dismiss⟧' });
    await userEvent.setup().click(dismiss);
    expect(document.querySelector('[data-recalc-banner]')).toBeNull();

    cleanup();
    show();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(document.querySelector('[data-recalc-banner]')).toBeNull();
  });
});
