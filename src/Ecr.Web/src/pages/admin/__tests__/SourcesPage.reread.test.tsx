import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';
import { SourceDeletionsQueryKey } from '@/features/integration/sourceDeletionApi';
import { testTheme } from '@/test/render';

/**
 * F322 on the Sources page: a refusal of a new reading (401, 403, 404...) takes away what was read before, in the pane and in the list on
 * the left; a failure that may pass leaves it under the notice.
 */
configure({ asyncUtilTimeout: 10_000 });

const Connection = {
  catalog: null,
  code: 'PI-MAIN',
  collectionSchedules: 0,
  endpoint: 'https://pi-main.example.invalid/api',
  hasSecret: false,
  authMode: 'Windows',
  hasPassword: false,
  credentialsState: 'Ok',
  credentialsRejectedAt: null,
  userName: null,
  id: 7,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: 'Main PI server' },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 1,
  transport: 'PiWebApi',
};

const Item = {
  code: 'STACK-1',
  dataSourceCode: 'PI-MAIN',
  dataSourceId: 7,
  displayName: 'Stack one',
  entityPath: null,
  id: 42,
  isActive: true,
  lastRun: null,
  oldestGap: null,
  registryDefId: null,
  transport: 'PiWebApi',
};

const Deleted = {
  id: 3,
  kind: 'SourceEntity',
  objectId: 43,
  code: 'STACK-2',
  name: 'Stack two',
  deletedAt: '2026-12-01T08:00:00Z',
  purgeAfter: '2026-12-31T08:00:00Z',
  reason: 'Not used',
  state: 'Deleted',
  canRestore: true,
  rowsPurged: 0,
  rowsTotal: 0,
  blocked: null,
};

const Me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Integration.View', 'Integration.Manage'],
  simulatedForUserId: null,
  userId: 1,
  userName: 'me',
};

const Lists = {
  '/api/v1/sources': { body: [Item], key: SourceEntitiesQueryKey },
  '/api/v1/data-sources': { body: [Connection], key: DataSourcesQueryKey },
  '/api/v1/source-deletions': { body: [Deleted], key: SourceDeletionsQueryKey },
} as const;
type List = keyof typeof Lists;

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json' },
  });

/** Opens the page at the address, then the named list answers with the status at the next reading. */
async function reread(address: string, seen: string, list: List, status: number): Promise<void> {
  let failing = false;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      if (failing && path === list) {
        return answer({ title: 'Refused', status, errorCode: `ECR-TEST-0${status}`, correlationId: 'corr', detail: null }, status);
      }
      if (path in Lists) return answer(Lists[path as List].body);
      if (path === '/api/v1/me') return answer(Me);
      return answer(path === '/api/v1/registries' ? [] : null);
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[address]}>
          <SourcesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findAllByText(seen);

  failing = true;
  await act(() => client.refetchQueries({ queryKey: Lists[list].key }));
  await waitFor(() => expect(document.body.textContent).toContain(`ECR-TEST-0${status}`));
}

const notice = (): Element | null => document.querySelector('[data-not-read-again]');

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Sources: a new reading of the items', () => {
  const places = [
    ['all connections', '/admin/sources'],
    ['one connection', '/admin/sources?panel=PI-MAIN'],
    ['one item', '/admin/sources?entity=42'],
  ] as const;

  for (const [place, address] of places) {
    it.each([403, 404])(`${place}: %i takes the items away`, async (status) => {
      await reread(address, 'Stack one', '/api/v1/sources', status);

      expect(screen.queryAllByText('Stack one')).toEqual([]);
      expect(notice()).toBeNull();
      expect(document.querySelector('[data-item-not-found]')).toBeNull();
      expect(document.querySelector('[data-table-state]')?.getAttribute('data-table-state')).toBe(status === 403 ? 'denied' : 'error');
    });

    it(`${place}: 503 leaves the items under one notice`, async () => {
      await reread(address, 'Stack one', '/api/v1/sources', 503);

      expect(screen.queryAllByText('Stack one').length).toBeGreaterThan(0);
      expect(document.querySelectorAll('[data-not-read-again]').length).toBe(1);
    });
  }
});

describe('Sources: a new reading of the connections and of the trash', () => {
  it.each([403, 404])('connections: %i takes their names away', async (status) => {
    await reread('/admin/sources', 'Main PI server', '/api/v1/data-sources', status);

    expect(screen.queryAllByText('Main PI server')).toEqual([]);
    expect(notice()).toBeNull();
  });

  it('connections: 503 leaves them under the notice', async () => {
    await reread('/admin/sources', 'Main PI server', '/api/v1/data-sources', 503);

    expect(screen.queryAllByText('Main PI server').length).toBeGreaterThan(0);
    expect(notice()).not.toBeNull();
  });

  it.each([403, 404])('trash: %i takes the rows away', async (status) => {
    await reread('/admin/sources?view=trash', 'Stack two', '/api/v1/source-deletions', status);

    expect(screen.queryAllByText('Stack two')).toEqual([]);
    expect(document.querySelector('[data-deleted-sources-empty]')).toBeNull();
  });

  it('trash: 503 leaves the rows under the notice', async () => {
    await reread('/admin/sources?view=trash', 'Stack two', '/api/v1/source-deletions', 503);

    expect(screen.queryAllByText('Stack two').length).toBeGreaterThan(0);
    expect(notice()).not.toBeNull();
  });
});
