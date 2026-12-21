import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage } from '@/pages/admin/HealthPage';
import { statusTable } from '@/shared/ui/StatusBadge';

/**
 * Health status is colored by the suite, not by the page itself.
 *
 * ⛔ Here stood its own `badgeColor(status)`: `Healthy → statusSuccess`,
 * `Degraded → statusWarning`, **everything else → `statusError`**. The last branch is
 * the defect the suite closes: `HealthReportDto.status` reaches the client as
 * a plain `string` (`schema.d.ts:9401`), so any new platform state
 * (`Starting`, `Unknown`) would arrive with no compiler complaint — and the page
 * would silently declare it a FAILURE. A red badge sends the operator to look for
 * a fault that does not exist; the truthful claim here is "attention, look into it"
 * (`UnknownStateTone`), and what needs sorting out is that the client has fallen behind.
 *
 * ⚠ The tone is read from the markup (`data-status-tone`), not from the CSS color: the color is
 * a consequence of the tone via `toneFills`, and checking it would mean checking
 * Mantine. The contrast of the tones themselves is guarded by
 * `shared/ui/__tests__/statusBadgeContrast.test.ts`.
 */

/**
 * ⚠ All three known states PLUS an unknown one — at once, in one response.
 * A test on `Healthy` alone would stay green even when all states became
 * neutral; the proof is precisely the DISTINCTION.
 *
 * ⚠ The report's aggregate status (`Degraded`) deliberately matches none of the
 * check statuses: otherwise `querySelector` by state would not tell WHICH of
 * the two badges it found — the header's or a card's.
 */
const report = {
  status: 'Degraded',
  totalDurationMs: 3,
  checks: [
    { name: 'db', status: 'Healthy', description: 'База доступна.', durationMs: 1, data: {} },
    { name: 'quartz', status: 'Unhealthy', description: 'Планувальник стоїть.', durationMs: 1, data: {} },
    { name: 'piaf', status: 'Starting', description: 'Адаптер піднімається.', durationMs: 1, data: {} },
  ],
};

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      new Response(JSON.stringify(report), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    ),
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

function badgeOf(state: string): Element | null {
  return document.querySelector(`[data-status-state="${state}"]`);
}

function toneOf(state: string): string | null {
  return badgeOf(state)?.getAttribute('data-status-tone') ?? null;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('HealthPage: тон статусу приходить із набору', () => {
  it('Unhealthy — відмова, Degraded — попередження, Healthy — нейтрально', async () => {
    respond();
    show();

    await screen.findByText('quartz');

    // ⛔ Mutation proof (RED if `badgeColor` is returned): the local helper
    // leaves neither `data-status-tone` nor `data-status-state` in the markup, so
    // every line below becomes `expected null to be …`.
    expect(toneOf('Unhealthy')).toBe('danger');
    expect(toneOf('Degraded')).toBe('warning');
    expect(toneOf('Healthy')).toBe('neutral');
  });

  it('стан, якого набір не знає, — попередження, а не оголошена відмова', async () => {
    /*
     * ⛔ Not a hypothesis: `HealthReportDto.status` is a `string`. It was on this branch that
     * the old `badgeColor` lied: `return 'statusError'` by default
     * meant "the system is down" for a state the page simply knows
     * nothing about.
     */
    expect(statusTable.health['Starting'], 'фікстура має бути СПРАВДІ невідомим станом').toBeUndefined();

    respond();
    show();

    await screen.findByText('piaf');

    expect(toneOf('Starting')).toBe('warning');
    expect(toneOf('Starting')).not.toBe('danger');
    expect(badgeOf('Starting')?.getAttribute('data-status-known')).toBe('false');

    // A known state is marked as known — the attribute is not a constant.
    expect(badgeOf('Healthy')?.getAttribute('data-status-known')).toBe('true');
  });

  it('підпис бере рядок каталогу, а не друкує код сервера', async () => {
    respond();
    show();

    await screen.findByText('quartz');

    /*
     * ⚠ This file does not load the catalog, so `t()` returns a marked key
     * (`D-138`) — and the key itself is the proof that the label went through `t()`, not
     * through `{check.status}`. Previously the screen showed the raw server code; now
     * the string comes from `09-seed.sql` (`status.health.*`), and that it exists there is
     * proven by `shared/ui/__tests__/StatusBadge.test.tsx` on the real seed.
     */
    expect(badgeOf('Unhealthy')?.textContent).toBe('⟦status.health.Unhealthy⟧');
    expect(badgeOf('Unhealthy')?.textContent).not.toBe('Unhealthy');
  });
});
