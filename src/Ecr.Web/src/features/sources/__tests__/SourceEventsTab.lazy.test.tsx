import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { testTheme } from '@/test/render';

/**
 * Laziness of "PI events" (HSE301 A6-UI, budget `D-132`): the tab code is not evaluated until the tab is opened,
 * and the mapping form until "Create mapping" is pressed.
 *
 * ⛔ How it is caught. The `vi.mock` factory runs when the module is IMPORTED for the first time; it only sets a flag and
 * returns the real module. A static import of the event table or the form from the drawer would evaluate them together with the sources page,
 * and the first check below would turn red. The same approach as in `MyTasksLauncher.test.tsx`; `fireEvent`,
 * not `userEvent`, for the same reason as there.
 *
 * ⛔ The order of checks matters: a module is evaluated once per file.
 */
const probe = vi.hoisted(() => ({ table: false, modal: false, rowWindow: false }));

// HSE301 A1: the row-window bindings section is also behind `import()`, only after the tab is opened.
vi.mock('@/features/sources/RowWindowMapsPanel', async (importOriginal) => {
  probe.rowWindow = true;
  return importOriginal();
});

vi.mock('@/features/sources/SourceEventsTable', async (importOriginal) => {
  probe.table = true;
  return importOriginal();
});

vi.mock('@/features/sources/SourceEventMapModal', async (importOriginal) => {
  probe.modal = true;
  return importOriginal();
});

import { SourcesPage } from '@/pages/admin/SourcesPage';
import { findConnectionPage } from '@/features/integration/__tests__/connectionPage';

/**
 * ⛔ Warm-up of `@mantine/dates` is not a speed-up but the cause of the `client` gate hang (2026-10-01: a vitest worker
 * was silent for 36 min on this file and died with code 1, `testTimeout` did not fire).
 *
 * The background `CollectionRunsPanel` pulls `DateInput` via `lazy(import('@/shared/dates/DateInputWithStyles'))`.
 * A cold `import()` of this module takes longer than raising the drawer, so at the moment of `fireEvent.click(tab)` its `<Suspense>`
 * boundary is still waiting, and the click (a synchronous `act`) catches TWO unfinished lazy loads: this one and the tab itself. React
 * inside the synchronous `act` queue flush renders the tree again and again (measured in the debugger: not a single
 * `scheduleUpdateOnFiber`, only `handleThrow` with the same `Promise` in turn in `FilterBar` and `TabsPanel`), and
 * the microtasks that would resolve `import()` never get a turn. The loop is synchronous, so the test timeout timer also
 * never gets a turn. It depended on whether `import()` finished before the click: locally (cold) it hung every time, in CI
 * rarely.
 *
 * ⚠ Only the shared date module is warmed up, NOT the modules under test (`SourceEventsTable`,
 * `SourceEventMapModal`, `RowWindowMapsPanel`): their `probe` flags stay honest.
 */
beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
}, 60_000);

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const Connection = {
  catalog: null,
  code: 'PI-MAIN',
  collectionSchedules: 0,
  endpoint: 'Server=pi-main',
  hasSecret: false,
  id: 7,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: 'Main PI server' },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 1,
  transport: 'PiSqlClient',
};

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Integration.View', 'Integration.Manage'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }
      if (path === '/api/v1/data-sources') return json([Connection]);
      if (path === '/api/v1/sources') {
        return json([
          {
            code: 'FLARE_EVENTS',
            dataSourceCode: 'PI-MAIN',
            dataSourceId: 7,
            displayName: null,
            entityPath: null,
            id: 42,
            isActive: true,
            lastRun: null,
            oldestGap: null,
            onMissingInSource: 'MarkOrphaned',
            registryDefId: null,
            transport: 'PiSqlClient',
            validFromAttribute: null,
            validToAttribute: null,
            validToInclusive: false,
          },
        ]);
      }
      if (path === '/api/v1/data-sources/7/event-templates') return json([]);
      if (path === '/api/v1/source-event-maps') return json([]);
      if (path === '/api/v1/documents') return json({ items: [], nextCursor: null, totalCount: 0 });
      if (path === '/api/v1/sources/42/source-events') return json({ items: [], nextCursor: null, totalCount: 0 });

      return json([]);
    }),
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('«Події з PI» — ліниво', () => {
  it('вкладка довантажується лише на клік, форма мапінгу — лише на «Створити мапінг»', async () => {
    respond();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={['/admin/sources?panel=PI-MAIN']}>
            <SourcesPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    const drawer = await findConnectionPage();
    const tab = await within(drawer).findByRole('tab', { name: '⟦sourceEvents.tab⟧' });
    expect(probe.table).toBe(false);
    expect(probe.modal).toBe(false);
    expect(probe.rowWindow).toBe(false);

    fireEvent.click(tab);

    await waitFor(() => expect(drawer.querySelector('[data-source-events-tab="PI-MAIN"]')).not.toBeNull());
    expect(probe.table).toBe(true);
    expect(probe.modal).toBe(false);
    await waitFor(() => expect(drawer.querySelector('[data-row-window-maps]')).not.toBeNull());
    expect(probe.rowWindow).toBe(true);

    fireEvent.click(await within(drawer).findByRole('button', { name: '⟦sourceEvents.mapCreate⟧' }));

    expect(await screen.findByRole('dialog', { name: '⟦sourceEvents.mapCreateTitle⟧' })).toBeTruthy();
    expect(probe.modal).toBe(true);
  });
});
