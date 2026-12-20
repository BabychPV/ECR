import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { statusTable } from '@/shared/ui/StatusBadge';

/**
 * A collection failure stops looking like a warning.
 *
 * ⛔ A defect recorded in the suite itself (`StatusBadge.statusTable`,
 * kind `collectionRun`): the page coloured the status of the last run
 * with the ternary `status === 'Succeeded' ? 'statusSuccess' : 'statusWarning'`.
 * That is, `Failed` — the source returned NOTHING — and `Degraded` — it returned
 * a part — had ONE colour. The operator saw yellow where there is no data
 * at all, and would look for the difference only in the number of points next to it.
 *
 * ⚠ The tone is read from the badge markup (`data-status-tone`), not from the CSS colour:
 * the colour is a consequence of the tone via `toneFills`, and checking it would mean
 * checking Mantine, not the decision itself. The contrast of the tones themselves is already guarded by
 * `shared/ui/__tests__/statusBadgeContrast.test.ts`.
 */
function sourceWith(status: string, id: number) {
  return {
    id,
    code: `FLD-${String(id)}`,
    displayName: `Source ${String(id)}`,
    entityPath: null,
    isActive: true,
    lastRun: { status, pointsRetrieved: 0, startedUtc: '2026-09-19T00:00:00Z' },
    oldestGap: null,
    transport: 'Rest',
  };
}

/*
 * ⚠ All three states of the server list AT ONCE, in one table: a test on one
 * `Failed` would stay green even when all three states became red
 * (the ternary «fixed» the other way round). The proof is precisely the DISTINCTION.
 */
const sources = [sourceWith('Succeeded', 1), sourceWith('Degraded', 2), sourceWith('Failed', 3)];

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: [],
            simulatedForUserId: null,
            userId: 1,
            userName: 'Тестовий адміністратор',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/data-sources')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/sources')) {
        return new Response(JSON.stringify(sources), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <SourcesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

function toneOf(state: string): string | null {
  return document.querySelector(`[data-status-state="${state}"]`)?.getAttribute('data-status-tone') ?? null;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SourcesPage: стан останнього збору', () => {
  it('Failed — відмова, Degraded — попередження, Succeeded — нейтрально', async () => {
    respond();
    show();

    await screen.findByText('Source 1');

    // ⛔ Mutation proof (RED before the fix): the ternary gave `Failed` the same
    // `statusWarning` as `Degraded`, i.e. `'warning'` would stand here.
    expect(toneOf('Failed')).toBe('danger');

    expect(toneOf('Degraded')).toBe('warning');
    expect(toneOf('Succeeded')).toBe('neutral');
  });

  it('стан, якого набір не знає, позначений як невідомий, а не мовчки перефарбований', async () => {
    /*
     * ⛔ Not a hypothesis: the run status reaches the client as a STRING
     * (`schema.d.ts`), so a new server state will arrive without a single complaint from
     * the compiler. The ternary turned any such state into a warning —
     * i.e. a new `Aborted` would have looked like «almost success» for years and nowhere
     * left a trace. The suite instead sets `data-status-known="false"`, by
     * which it is visible both in the DOM and in the snapshot.
     */
    expect(statusTable.collectionRun['Aborted'], 'фікстура має бути СПРАВДІ невідомим станом').toBeUndefined();

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/api/v1/data-sources')) {
          return new Response(JSON.stringify([]), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        if (url.includes('/api/v1/sources')) {
          return new Response(JSON.stringify([sourceWith('Aborted', 9)]), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        return new Response(JSON.stringify(null), { status: 200 });
      }),
    );
    show();

    await screen.findByText('Source 9');

    const badge = document.querySelector('[data-status-state="Aborted"]');
    expect(badge?.getAttribute('data-status-known')).toBe('false');
    expect(badge?.getAttribute('data-status-tone')).toBe('warning');
  });
});
