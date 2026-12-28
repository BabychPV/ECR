import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { SourcesPage } from '@/pages/admin/SourcesPage';

/**
 * `U-09` for `/admin/sources` — the same rule that was set in `U-08`: on
 * the screen exactly ONE empty state is visible at a time, the one that explains the nearest
 * obstacle.
 *
 * ⛔ There used to be THREE in a row: «No collection sources configured», «No connections configured», «No collection runs». An entity
 * belongs to a CONNECTION and a run to the entity, so the nearest obstacle is «there are no connections», the only one with its own
 * action. F294 keeps the rule on the new page: without connections there are neither tabs nor counters, only that one state.
 *
 * ⛔ Mutation proof — `nothing = false` in `SourcesPage.tsx`: the first case goes RED.
 */

const Connection = {
  catalog: 'ProdAF',
  code: 'PI-MAIN',
  collectionSchedules: 3,
  endpoint: 'https://pi.example.invalid/piwebapi',
  hasSecret: false,
  id: 7,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: 'Main PI server' },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 12,
  transport: 'PiWebApi',
};

const Entity = {
  id: 1,
  code: 'FLD-1',
  dataSourceCode: 'PI-MAIN',
  dataSourceId: 7,
  displayName: 'Field weather feed',
  entityPath: null,
  isActive: true,
  lastRun: null,
  oldestGap: null,
  transport: 'Rest',
};

const SeededStrings: Record<string, string> = {
  'sources.title': 'Sources',
  'sources.connections': 'Connections',
  'sources.connectionsEmpty': 'No connections configured',
  'sources.page.all': 'All connections',
  'sources.page.allEmpty': 'Nothing is read yet',
  'sources.page.history': 'Read history',
  'sources.page.whatIsRead': 'What is read',
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Server: as many connections as the case asks for; everything else is empty. */
function serve(connections: readonly unknown[], entities: readonly unknown[] = []): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const path = new URL(url, 'http://localhost').pathname;

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Integration.View'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (path.endsWith('/api/v1/data-sources')) return json(connections);
      if (path.endsWith('/api/v1/sources')) return json(entities);
      if (path.endsWith('/api/v1/collection-runs')) return json({ items: [], nextCursor: null });

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/sources']}>
          <SourcesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Headings of the empty states: the page's own and the shared `EmptyState` (`Title order={4}`). */
function emptyStateHeadings(): string[] {
  return [...document.querySelectorAll('.ecr-src-empty h2, .ecr-src-empty h3, h4')].map((node) => node.textContent ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SourcesPage: рівно один порожній стан (U-09)', () => {
  it("з'єднань немає — на екрані лише «No connections configured»", async () => {
    serve([]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('No connections configured');

    expect(
      emptyStateHeadings(),
      'на екрані більше одного порожнього стану',
    ).toEqual(['No connections configured']);

    // The lists that depend on a connection are silent ENTIRELY: a tab «Read history» without content would be the same emptiness.
    expect(screen.queryAllByRole('tab')).toEqual([]);
    expect(document.querySelector('[data-read-state]')).toBeNull();
  });

  it("з'єднання є — розділ сутностей повертається і має власний заголовок", async () => {
    serve([Connection]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Nothing is read yet');
    expect(emptyStateHeadings()).toEqual(['Nothing is read yet']);
    expect(screen.getByRole('heading', { level: 2, name: 'All connections' })).toBeDefined();
    expect(screen.getByRole('tab', { name: 'What is read' })).toBeDefined();
    expect(screen.getByRole('tab', { name: 'Read history' })).toBeDefined();
  });

  it("з'єднань немає, але сутності Є — рядки сутностей на екрані, не сховані", async () => {
    /*
     * ⛔ The limit of the rule: the lists are silent only when they have NOTHING of their own to show. The first edition of `U-09` hid the
     * entities merely by the absence of connections, and with the placeholder it hid the real rows.
     *
     * ⛔ Mutation proof: `nothing` without the check of the entities → this case is red («Field weather feed» not found).
     */
    serve([], [Entity]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Field weather feed');

    expect(screen.getByRole('tab', { name: 'What is read' })).toBeDefined();
    expect(emptyStateHeadings()).toEqual([]);
  });
});
