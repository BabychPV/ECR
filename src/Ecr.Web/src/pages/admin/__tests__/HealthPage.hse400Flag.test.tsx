import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage, diagnostics } from '@/pages/admin/HealthPage';

vi.mock('@/shared/ui/notify', () => ({ showDone: vi.fn(), showApiError: vi.fn() }));

/**
 * ✎ P4 (direct-ref cleanup): прапор складу HSE400 («читати склад з документа») і його попередження знято — склад
 * читає пряме посилання DOCVALUE, а не довідник. Сервер більше не віддає ці поля; екран не має ні рядка, ні банера,
 * ні рядка в діагностиці — навіть якщо старий процес ще віддав би їх у блоці calculations.
 */
const Facts = {
  productVersion: '1.4.2',
  startedAt: '2026-09-19T03:00:00Z',
  environment: 'Production',
  notificationTransport: { isConfigured: false, kind: null },
  logDirectory: null,
  calculations: { hse400SourceState: 'any', hse400ApprovedMonths: 3, hse400SourceWarning: false },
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
    expect(text).toContain('Hse400SourceState: any');
  });
});