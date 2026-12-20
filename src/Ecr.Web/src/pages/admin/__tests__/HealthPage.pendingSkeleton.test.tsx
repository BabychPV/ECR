import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage } from '@/pages/admin/HealthPage';

/**
 * RC19: first open of Health — the `/health/ready` report gathers all checks and may take 12–16 s.
 * The page must not look frozen: the header stands immediately, and instead of a single "Loading…" line
 * section skeletons (of the real shape) with an explanation are drawn.
 */
afterEach(() => vi.unstubAllGlobals());

function show(): void {
  // Requests never respond — the page stays in the waiting state.
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => undefined)));
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <HealthPage />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('HealthPage: очікування першого звіту', () => {
  it('шапка видна одразу, а секції — скелетом із поясненням, не голим «Loading»', () => {
    show();

    expect(screen.getByRole('heading', { level: 1 })).toBeTruthy();
    const skeleton = screen.getByTestId('health-checks-skeleton');
    expect(skeleton.getAttribute('aria-busy')).toBe('true');
    expect(skeleton.textContent).toContain('⟦health.checking⟧');
    // The "no checks at all" empty state is not drawn next to the skeleton (audit P1-3).
    expect(screen.queryByText('⟦health.noChecks⟧')).toBeNull();
  });
});
