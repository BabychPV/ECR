import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { vi } from 'vitest';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { testTheme } from '@/test/render';

/** The Sources page over an invented server: what it was asked for, and where the address went. */

export const Administrator = ['Integration.View', 'Integration.Manage', 'Integration.EditSchedule', 'System.ViewHealth'];

export function connection(id: number, code: string, over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    authMode: 'Service',
    catalog: null,
    code,
    collectionSchedules: 0,
    credentialsState: 'Ok',
    endpoint: `https://${code.toLowerCase()}.example.invalid/piwebapi`,
    hasSecret: false,
    id,
    isActive: true,
    maxParallel: 4,
    nameL10n: { en: `Name of ${code}` },
    rowVersion: 'AAAAAAAAB9E=',
    secondaryEndpoint: null,
    sourceEntities: 1,
    transport: 'PiSqlClient',
    ...over,
  };
}

export function item(id: number, source: Record<string, unknown>, over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    code: `ITEM_${String(id)}`,
    dataSourceCode: source['code'],
    dataSourceId: source['id'],
    displayName: `Item ${String(id)}`,
    entityPath: null,
    gapOverDays: null,
    id,
    isActive: true,
    keyAttribute: null,
    kind: 'EventTemplate',
    lastRun: {
      errorMessage: null,
      finishedAt: '2026-12-28T06:00:00Z',
      pointsRetrieved: 12,
      startedAt: '2026-12-28T05:59:00Z',
      status: 'Succeeded',
    },
    oldestGap: null,
    onMissingInSource: 'MarkOrphaned',
    registryDefId: null,
    removalBlocked: false,
    scheduleOff: false,
    target: null,
    transport: source['transport'],
    validFromAttribute: null,
    validToAttribute: null,
    validToInclusive: false,
    ...over,
  };
}

export const run = (id: number, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  dataSourceCode: 'PI_A',
  dataSourceId: 1,
  durationMs: 1200,
  finishedAt: '2026-12-28T06:00:00Z',
  hasError: false,
  id,
  isCatchUp: false,
  pointsRetrieved: 12,
  rangeFrom: '2026-12-21T00:00:00Z',
  rangeTo: '2026-12-28T00:00:00Z',
  sourceEntityCode: 'ITEM_1',
  sourceEntityId: 1,
  sourceEntityName: 'Item 1',
  startedAt: '2026-12-28T05:59:00Z',
  status: 'Succeeded',
  triggeredByUserId: null,
  ...over,
});

export interface World {
  readonly connections?: readonly unknown[];
  readonly items?: readonly unknown[];
  readonly schedules?: readonly unknown[];
  readonly runs?: readonly unknown[];
  readonly deletions?: readonly unknown[];
  readonly permissions?: readonly string[];
  readonly simulation?: boolean;
}

export interface Asked {
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly body: unknown;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/** Starts the server and returns the list of its requests, which grows as the page asks. */
export function serve(world: World): Asked[] {
  const asked: Asked[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(input instanceof Request ? input.url : String(input), 'http://localhost');
      const path = url.pathname;
      const method = init?.method ?? 'GET';
      asked.push({ method, path, query: url.search, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });

      if (path.endsWith('/sync')) return json({ jobId: 'sync-1' }, 202);
      if (path.endsWith('/collect')) return json({ jobId: 'collect-1' }, 202);
      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: world.simulation === true,
          language: 'en',
          mustChangePassword: false,
          permissions: world.permissions ?? Administrator,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }
      if (path.endsWith('/api/v1/data-sources')) return json(world.connections ?? []);
      if (path.endsWith('/api/v1/sources')) return json(world.items ?? []);
      if (path.endsWith('/api/v1/collection-schedules')) return json(world.schedules ?? []);
      if (path.endsWith('/api/v1/collection-runs')) return json({ items: world.runs ?? [], nextCursor: null });
      if (path.endsWith('/coverage-events')) return json({ items: [], nextCursor: null });
      if (path.endsWith('/api/v1/source-deletions')) return json(world.deletions ?? []);
      if (path.endsWith('/api/v1/registries')) return json([]);
      if (path.endsWith('/event-maps')) return json({ maps: [] });

      return json(null);
    }),
  );

  return asked;
}

/** Paths of the page's own requests (without the profile and the texts), each once per request. */
export function pagePaths(asked: readonly Asked[]): string[] {
  return asked.map((entry) => entry.path).filter((path) => !path.endsWith('/me') && !path.includes('ui-strings')).sort();
}

export function openSources(search = ''): { address: () => string } {
  let shown = '';
  function Address(): null {
    const location = useLocation();
    shown = location.pathname + location.search;

    return null;
  }

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[`/admin/sources${search}`]}>
          <SourcesPage />
          <Address />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  return { address: () => shown };
}
