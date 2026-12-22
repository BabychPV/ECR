import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage, diagnostics } from '@/pages/admin/HealthPage';

vi.mock('@/shared/ui/notify', () => ({ showDone: vi.fn(), showApiError: vi.fn() }));

/**
 * Source templates on the "System health" page: one row per source with its gate (`any` / `approvedOnly`) and approved months,
 * and one warning per source that has a problem, with text by gate.
 */
const Facts = {
  productVersion: '1.4.2',
  startedAt: '2026-09-19T03:00:00Z',
  environment: 'Production',
  notificationTransport: { isConfigured: false, kind: null },
  logDirectory: null,
};

interface Source {
  code?: string;
  state: string;
  months: number | null;
  warning: boolean;
}

function facts(...sources: Source[]): object {
  return {
    ...Facts,
    calculations: {
      sourceDocuments: sources.map(({ code = 'SRC_A', state, months, warning }) => ({
        templateCode: code,
        state,
        approvedMonths: months,
        warning,
      })),
    },
  };
}

function serve(body: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const payload = String(input).includes('/api/v1/health/facts')
        ? body
        : { status: 'Healthy', totalDurationMs: 1, checks: [] };

      return Promise.resolve(
        new Response(JSON.stringify(payload), { status: 200, headers: { 'Content-Type': 'application/json' } }),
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

const banner = (): Element | null => document.querySelector('[data-testid="health-source-document-warning"]');

/** The value text of the source gate row (the neighbor of the label in a key-value pair). */
function sourceValue(): string {
  const label = screen.getByText('⟦health.facts.hse400Source (template=SRC_A)⟧');
  const pair = label.parentElement;

  return (pair?.textContent ?? '').replace(label.textContent ?? '', '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('source templates on the "System health" page', () => {
  it('approvedOnly, усі місяці з даними затверджені — рядок фактів зі станом і місяцями, без попередження', async () => {
    serve(facts({ state: 'approvedOnly', months: 11, warning: false }));
    show();

    expect(await screen.findByText('⟦health.facts.hse400Source (template=SRC_A)⟧')).toBeDefined();
    const value = sourceValue();
    expect(value).toContain('⟦health.facts.hse400Source.approvedOnly⟧ · ');
    expect(value).toContain('health.facts.hse400Source.approvedMonths');
    expect(banner()).toBeNull();
  });

  it('any — попередження з текстом «ще читає незатверджене»', async () => {
    serve(facts({ state: 'any', months: 3, warning: true }));
    show();

    expect(await screen.findByText('⟦health.hse400SourceWarning.title (template=SRC_A)⟧')).toBeDefined();
    expect(screen.getByText('⟦health.hse400SourceWarning.textAny (template=SRC_A)⟧')).toBeDefined();
    expect(screen.queryByText('⟦health.hse400SourceWarning.textApprovedOnly (template=SRC_A)⟧')).toBeNull();
    const value = sourceValue();
    expect(value).toContain('⟦health.facts.hse400Source.any⟧ · ');
    expect(value).toContain('health.facts.hse400Source.approvedMonths');
  });

  it('approvedOnly, але місяць із даними не затверджений — попередження з текстом «за місяць немає даних»', async () => {
    serve(facts({ state: 'approvedOnly', months: 10, warning: true }));
    show();

    expect(await screen.findByText('⟦health.hse400SourceWarning.textApprovedOnly (template=SRC_A)⟧')).toBeDefined();
    expect(screen.queryByText('⟦health.hse400SourceWarning.textAny (template=SRC_A)⟧')).toBeNull();
  });

  it('two sources: a row for each, a warning only for the one with a problem', async () => {
    serve(
      facts(
        { code: 'SRC_A', state: 'approvedOnly', months: 12, warning: false },
        { code: 'SRC_B', state: 'any', months: 3, warning: true },
      ),
    );
    show();

    expect(await screen.findByText('⟦health.facts.hse400Source (template=SRC_A)⟧')).toBeDefined();
    expect(screen.getByText('⟦health.facts.hse400Source (template=SRC_B)⟧')).toBeDefined();
    expect(document.querySelectorAll('[data-testid="health-source-document-warning"]')).toHaveLength(1);
    expect(screen.getByText('⟦health.hse400SourceWarning.textAny (template=SRC_B)⟧')).toBeDefined();
  });

  it('an old server process without the field: no row, no warning, no error', async () => {
    serve({ ...Facts, calculations: { hse400SourceState: 'any' } });
    show();

    await screen.findByText('1.4.2');
    expect(screen.queryByText(/health\.facts\.hse400Source/)).toBeNull();
    expect(banner()).toBeNull();
  });

  it('джерел ніхто не читає — ні рядка, ні попередження (D15-06)', async () => {
    serve(facts());
    show();

    await screen.findByText('1.4.2');
    expect(screen.queryByText(/health\.facts\.hse400Source/)).toBeNull();
    expect(banner()).toBeNull();
  });

  it('невідомий стан воріт — мітка сервера, без вигаданого перекладу; місяців немає — без них', async () => {
    serve(facts({ state: 'block', months: null, warning: false }));
    show();

    expect(await screen.findByText('⟦health.facts.hse400Source (template=SRC_A)⟧')).toBeDefined();
    expect(screen.getByText('block')).toBeDefined();
  });

  it('копія діагностики містить стан воріт, місяці й попередження', () => {
    const text = diagnostics({
      ready: undefined,
      db: undefined,
      facts: facts(
        { state: 'any', months: 3, warning: true },
        { code: 'SRC_B', state: 'approvedOnly', months: null, warning: false },
      ) as never,
      checkedAt: null,
    } as never);

    expect(text).toContain('SourceDocument SRC_A: any · approved months: 3 · WARNING: unapproved source');
    expect(text).toContain('SourceDocument SRC_B: approvedOnly · approved months: n/a');
  });
});
