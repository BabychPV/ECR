import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage } from '@/pages/admin/HealthPage';

/**
 * UI pass, F7: the "Missing filegroups" row must not be an empty cell.
 *
 * ⛔ Emptiness here reads TWO ways — "there are no missing groups" and "the row did not
 * load" — while the other eight rows of the panel have values, so a single
 * empty one among them looks exactly like a failure. The cause was `String(value)`:
 * `missingFilegroups` and `limitations` are LISTS (`DatabaseHealthCheck.cs`),
 * and `String([])` is an empty string.
 *
 * ⚠ Its own sample, not the shared `health-response.json`: the shared one has no such
 * fields at all (only `edition`/`rcsi`/`partitionsAhead`), so
 * it does not reproduce an empty list. The shared sample remains the proof of the response SHAPE
 * (`health.test.tsx`); this test is the proof of displaying an empty value.
 */
const report = {
  status: 'Healthy',
  totalDurationMs: 1.5,
  checks: [
    {
      name: 'db',
      status: 'Healthy',
      description: 'База доступна.',
      durationMs: 1.1,
      data: {
        edition: 'Enterprise Developer Edition (64-bit)',
        filegroups: ['PRIMARY', 'FG_FACTS_2026'],
        // ⛔ Exactly what a healthy system shows: not a single missing group.
        missingFilegroups: [],
        limitations: [],
        partitionsAhead: 15,
      },
    },
  ],
};

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(() =>
      Promise.resolve(
        new Response(JSON.stringify(report), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <HealthPage />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The text of the value cell in the row with this label. */
async function valueOf(labelKey: string): Promise<string> {
  const label = await screen.findByText(`⟦${labelKey}⟧`);
  // ⚠ UI-39: the database details are a `KeyValue` list (`<dl>`), as in the mockup, not a table.
  const item = label.closest('[data-key-value-item]');

  expect(item).not.toBeNull();

  return item?.querySelector('dd')?.textContent ?? '';
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Панель бази: порожнє значення видно', () => {
  it('F7: порожній перелік відсутніх файлових груп показано знаком, а не порожньою клітинкою', async () => {
    show();

    // ⛔ Main assertion. Mutation proof: return `String(value)`
    // instead of `fieldValue(value)` in `HealthPage.tsx` — and here it will be `''`.
    expect(await valueOf('health.database.missingFilegroups')).toBe('—');

    // The same defect was in the panel's second list as well.
    expect(await valueOf('health.database.limitations')).toBe('—');
  });

  it('F7: непорожній перелік читається як перелік, а не як зліплений рядок', async () => {
    show();

    // ⚠ `String(['PRIMARY','FG_FACTS_2026'])` gives `PRIMARY,FG_FACTS_2026` —
    // without a space, i.e. it looks like one long group name.
    expect(await valueOf('health.database.filegroups')).toBe('PRIMARY, FG_FACTS_2026');
  });

  it('F7: значення, які й до фіксу були видимі, лишились незмінними', async () => {
    show();

    expect(await valueOf('health.database.edition')).toBe('Enterprise Developer Edition (64-bit)');
    expect(await valueOf('health.database.partitionsAhead')).toBe('15');
  });
});
