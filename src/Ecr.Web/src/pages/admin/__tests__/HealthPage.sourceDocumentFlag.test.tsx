import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage, diagnostics } from '@/pages/admin/HealthPage';

vi.mock('@/shared/ui/notify', () => ({ showDone: vi.fn(), showApiError: vi.fn() }));

/**
 * ✎ P4 (direct-ref cleanup): the HSE400 composition flag ("read composition from the document") and its warning are removed — the composition
 * is read by the direct DOCVALUE reference, not by the reference list. The server no longer returns these fields; the screen has no row, no banner,
 * no diagnostics row — even if an old process still returned them in the calculations block.
 */
const Facts = {
  productVersion: '1.4.2',
  startedAt: '2026-09-19T03:00:00Z',
  environment: 'Production',
  notificationTransport: { isConfigured: false, kind: null },
  logDirectory: null,
  calculations: { sourceDocuments: [{ templateCode: 'SRC_A', state: 'any', approvedMonths: 3, warning: false }] },
};

function serve(facts: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const body = String(input).includes('/api/v1/health/facts')
        ? facts
        : { status: 'Healthy', totalDurationMs: 1, checks: [] };

      return Promise.resolve(
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <HealthPage />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('P4: прапора складу HSE400 на сторінці «Здоров’я системи» немає', () => {
  it('ні рядка фактів, ні банера попередження', async () => {
    serve(Facts);
    show();

    await screen.findByText('1.4.2');
    expect(screen.queryByText('⟦health.facts.hse400Composition⟧')).toBeNull();
    expect(document.querySelector('[data-testid="health-hse400-warning"]')).toBeNull();
  });

  it('діагностика для тикета не називає прапор складу', () => {
    const text = diagnostics({
      ready: undefined,
      db: undefined,
      facts: Facts as unknown as Parameters<typeof diagnostics>[0]['facts'],
      checkedAt: null,
    });

    expect(text).not.toContain('Hse400ReadFromDocument');
    expect(text).toContain('SourceDocument SRC_A: any');
  });
});