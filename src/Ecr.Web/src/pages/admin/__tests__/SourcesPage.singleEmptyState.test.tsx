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
 * ⛔ There used to be THREE in a row: «No collection sources configured», «No connections
 * configured», «No collection runs». The causal order between them is the reverse of the
 * visual one: a collection entity belongs to a CONNECTION, a run belongs to the entity.
 * So the nearest obstacle is «there are no connections», and its section (the only one with
 * its own action «New connection») stays alone.
 *
 * ⛔ Mutation proof — `hasConnections = true` in `SourcesPage.tsx`: the first
 * case goes RED (three level-4 headings instead of one).
 * `hasConnections = false` turns the second red — it guards that the edit did not
 * swallow both sections where connections ARE present.
 *
 * ⚠ The third claim of the first case is about the heading of the entities section,
 * which it did not have at all (unlike «Connections» next to it); it is
 * checked in the case where the section is visible.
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
  'sources.entity': 'Entity',
  'sources.entities': 'Entities',
  'sources.transport': 'Transport',
  'sources.lastRun': 'Last run',
  'sources.gap': 'Gap',
  'sources.connection': 'Connection',
  'sources.connections': 'Connections',
  'sources.state': 'State',
  'sources.schedules': 'Schedules',
  'sources.empty': 'No collection sources configured',
  'sources.entitiesEmpty': 'No entities to collect yet',
  'sources.entitiesEmptyHint':
    'A connection can also serve other purposes, such as gas composition, and then has no collection entities.',
  'sources.emptyHint': 'Without sources the system works fine: data is entered by hand.',
  'sources.connectionsEmpty': 'No connections configured',
  'sources.connectionsEmptyHint':
    'A connection says where data is collected from; entities and schedules are attached to it.',
  'collectionRuns.title': 'Collection runs',
  'collectionRuns.empty': 'No collection runs',
  'collectionRuns.emptyHint': 'Nothing has been collected in this window.',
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

/** Headings of the placeholder screens: `EmptyState`/`ForbiddenState` — `Title order={4}`. */
function emptyStateHeadings(): string[] {
  return screen.queryAllByRole('heading', { level: 4 }).map((node) => node.textContent ?? '');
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

    // The two subordinate sections stay silent ENTIRELY — not only their placeholders but also
    // the sections themselves: the heading «Collection runs» without content would be the same
    // emptiness, only without an explanation.
    expect(screen.queryByText('No collection sources configured')).toBeNull();
    expect(screen.queryByText('No collection runs')).toBeNull();
    expect(screen.queryByRole('heading', { name: 'Collection runs' })).toBeNull();
  });

  it("з'єднання є — розділ сутностей повертається і має власний заголовок", async () => {
    serve([Connection]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('No entities to collect yet');
    expect(screen.queryByText('No collection sources configured')).toBeNull();

    /*
     * ⛔ This section had no heading at all — unlike
     * «Connections» next to it, because of which three tables in a row read as one
     * broken one. The level is the same as in the neighbouring sections (`order={2}`).
     */
    expect(screen.getByRole('heading', { level: 2, name: 'Entities' })).toBeDefined();
    expect(screen.getByRole('heading', { level: 2, name: 'Connections' })).toBeDefined();
    expect(screen.getByRole('heading', { level: 2, name: 'Collection runs' })).toBeDefined();
  });

  it("з'єднань немає, але сутності Є — рядки сутностей на екрані, не сховані", async () => {
    /*
     * ⛔ The limit of the rule. A subordinate section is silent only when it has
     * NOTHING of its own to show. The first edition of `U-09` hid the entities merely by
     * the absence of connections — and together with the placeholder it hid the real rows
     * (`SourcesPage.perRowCollect/inactiveA11y/runStatusTone` failed).
     *
     * ⛔ Mutation proof: `showSubordinate = hasConnections` → this case is
     * red («Field weather feed» not found).
     */
    serve([], [Entity]);
    await loadCatalog('en', 'private');

    show();

    await screen.findByText('Field weather feed');

    expect(screen.getByRole('heading', { level: 2, name: 'Entities' })).toBeDefined();
    // The empty state of entities is NOT shown — there are rows; the only placeholder is the connections one.
    expect(screen.queryByText('No collection sources configured')).toBeNull();
  });
});
