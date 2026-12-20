import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { HealthPage, checkLabel } from '@/pages/admin/HealthPage';

/**
 * `U-14`: status cards were named by the check registration names — `db`,
 * `jobs`, `sources` (`Program.cs`), in lowercase, above a fully human
 * sentence under them ("Database is available.").
 *
 * ⚠ The second case is just as mandatory: the set of checks is defined by the SERVER, and
 * a fourth will appear in the report before the string for it in `09-seed.sql`. Then
 * the card must keep its name, not `⟦health.check.smtp⟧`.
 */

const SeededStrings: Record<string, string> = {
  'health.title': 'Health',
  'health.check.db': 'Database',
  'health.check.jobs': 'Background jobs',
  'health.check.sources': 'Collection sources',
};

const report = {
  status: 'Healthy',
  totalDurationMs: 2,
  checks: [
    { name: 'db', status: 'Healthy', description: 'Database is available.', durationMs: 1, data: {} },
    { name: 'jobs', status: 'Healthy', description: 'The scheduler is running.', durationMs: 1, data: {} },
    { name: 'sources', status: 'Healthy', description: 'No active collection sources.', durationMs: 1, data: {} },
    // ⛔ A check that is not in the string catalog.
    { name: 'smtp', status: 'Healthy', description: 'Mail transport is configured.', durationMs: 1, data: {} },
  ],
};

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

beforeEach(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      return json(report);
    }),
  );

  await loadCatalog('en', 'private');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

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

describe('Картки стану названі людською мовою (U-14)', () => {
  it('ФВ-10.8: заголовок картки — рядок каталогу, а не ідентифікатор перевірки', async () => {
    show();

    // ⛔ This is exactly what breaks by returning `{check.name}` in the card heading.
    expect(await screen.findByText('Database')).not.toBeNull();
    expect(await screen.findByText('Background jobs')).not.toBeNull();
    expect(await screen.findByText('Collection sources')).not.toBeNull();

    // ⚠ And the identifiers themselves are no longer on screen — otherwise "the name
    // appeared" would only mean "another string was added next to the code".
    expect(screen.queryByText('db')).toBeNull();
    expect(screen.queryByText('jobs')).toBeNull();
    expect(screen.queryByText('sources')).toBeNull();
  });

  it('НЕВІДОМА перевірка лишається під власним іменем, а не під позначеним ключем', async () => {
    show();

    expect(await screen.findByText('smtp')).not.toBeNull();
    expect(screen.queryByText('⟦health.check.smtp⟧')).toBeNull();
  });

  it('запасний варіант — сам ідентифікатор, і він не містить позначки', () => {
    expect(checkLabel('db')).toBe('Database');
    expect(checkLabel('smtp')).toBe('smtp');
    expect(checkLabel('smtp')).not.toContain('⟦');
  });
});
