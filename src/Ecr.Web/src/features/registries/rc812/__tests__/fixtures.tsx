import { vi } from 'vitest';
import { render, type RenderResult } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { RegistryBatchItem, RegistryBatchResult, RegistryRow, RegistryRowsPage } from '@/features/registries/rows/api';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { RegistryDataPage } from '../RegistryDataPage';

/**
 * The shared stand of the registry data editor tests (`FR-8.12`).
 *
 * ⚠ The catalog strings are `09-seed.sql` ITSELF (`Catalog` of the availability set), not a copy here: the test sees
 * the same texts as the user, and a key forgotten in the seed gives `⟦…⟧` on screen.
 */
export const SeededStrings: Record<string, string> = Catalog;

export const registries = [
  { id: 1, code: 'FLARE_CASE', nameL10n: { values: { en: 'Stream cases' } }, fields: [], isTemporal: false, isHierarchical: false, sourceKind: 'Master' },
  { id: 2, code: 'FLARE', nameL10n: { values: { en: 'Flare streams' } }, fields: [], isTemporal: false, isHierarchical: false, sourceKind: 'Master' },
];

const fieldDto = (id: number, code: string, en: string, dataType: string, isRequired: boolean, lookup: number | null = null) => ({
  id,
  code,
  dataType,
  isRequired,
  isScopeField: false,
  lookupRegistryDefId: lookup,
  nameL10n: { values: { en } },
  unitId: null,
});

export const definition = {
  id: 1,
  code: 'FLARE_CASE',
  codeMode: 'Auto',
  dataRevision: 3,
  definitionVersion: 2,
  isTemporal: false,
  nameL10n: { values: { en: 'Stream cases' } },
  sourceKind: 'Master',
  mappings: [],
  relations: [],
  rules: [],
  fields: [
    fieldDto(11, 'STREAM', 'Stream', 'Lookup', true, 2),
    fieldDto(12, 'CASE_NAME', 'Case name', 'String', true),
    fieldDto(13, 'T_C', 'Temperature', 'Decimal', false),
  ],
  keys: [
    { id: 5, code: 'PK', fieldCodes: ['STREAM', 'CASE_NAME'], ignoreCase: true, isActive: true, isPrimary: true, nameL10n: { values: { en: 'Primary' } } },
  ],
};

export const storedRows: RegistryRow[] = [
  {
    id: 4411,
    code: 'E000004411',
    display: '1D-2 · 370 Winter',
    parentEntryId: null,
    validFrom: null,
    validTo: null,
    version: 'AAABkWmN3kM=',
    values: {
      STREAM: { value: '162', display: '1D-2 · HP Separator Gas', unit: null },
      CASE_NAME: { value: '370 Winter', display: null, unit: null },
      T_C: { value: '45.1234567891234', display: null, unit: 'degC' },
    },
  },
  {
    id: 4412,
    code: 'E000004412',
    display: '1D-2 · 370 Summer',
    parentEntryId: null,
    validFrom: null,
    validTo: null,
    version: 'AAABkWmN3kQ=',
    values: {
      STREAM: { value: '162', display: '1D-2 · HP Separator Gas', unit: null },
      CASE_NAME: { value: '370 Summer', display: null, unit: null },
    },
  },
];

/** The sent batch: `dryRun` and rows. */
export interface SentBatch {
  readonly dryRun: boolean;
  readonly items: RegistryBatchItem[];
}

export interface ServerOptions {
  readonly permissions?: string[];
  /** The batch response; by default — everything passed. */
  readonly batch?: (sent: SentBatch) => RegistryBatchResult;
  readonly rows?: RegistryRow[];
  /** What is stored at the moment of a request for rows; goes before `rows`. */
  readonly rowsNow?: () => RegistryRow[];
  /** A save (not `dryRun`) answers only after this promise — "request in flight". */
  readonly holdCommit?: Promise<unknown>;
  /** The row list AFTER a save answers only after this promise — "re-request after save in flight" (L9-03). */
  readonly holdRowsAfterCommit?: Promise<unknown>;
  /** The response status for rows of the `STREAM` target registry (`Lookup` matching); 200 by default. */
  readonly lookupStatus?: number;
  /** Pages of the `STREAM` target registry by cursor (`null` - the first one); by default one page with one entry. */
  readonly lookupPage?: (cursor: string | null) => RegistryRowsPage;
  /** Who reads the changed values (`GET …/value-readers`); by default - nobody. */
  readonly readers?: { readonly total: number; readonly mayRead: number; readonly namesShown: boolean; readonly items: unknown[] };
  /** A "through the user's eyes" simulation session (`/me.isSimulation`). */
  readonly simulation?: boolean;
  /** The registry is archived: the description says so and the list leaves it out. */
  readonly archived?: boolean;
  /** A `Unit` field is added after the others, and these are the units of the catalog; by default - no such field. */
  readonly units?: readonly { readonly id: number; readonly code: string }[];
}

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

export function passed(sent: SentBatch): RegistryBatchResult {
  return {
    applied: !sent.dryRun,
    dryRun: sent.dryRun,
    added: 0,
    updated: sent.items.length,
    deleted: 0,
    unchanged: 0,
    rows: sent.items.map((item) => ({ clientRowId: item.clientRowId, entryId: item.id, errors: [], status: 'updated', version: 'next' })),
  };
}

/** Replaces the network; returns the log of sent batches. */
export function mockServer(options: ServerOptions = {}): SentBatch[] {
  const sent: SentBatch[] = [];
  let committed = false;
  const me = {
    denies: [],
    grants: {},
    isSimulation: options.simulation === true,
    language: 'en',
    mustChangePassword: false,
    permissions: options.permissions ?? ['Registry.View', 'Registry.EditData'],
    simulatedForUserId: null,
    userId: 1,
    userName: 'tester',
  };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = (init?.method ?? 'GET').toUpperCase();

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      if (url.includes('/api/v1/me')) return json(me);
      if (method === 'POST' && url.includes('/entries/batch')) {
        const batch: SentBatch = {
          dryRun: url.includes('dryRun=true'),
          items: (JSON.parse(String(init?.body)) as { items: RegistryBatchItem[] }).items,
        };
        sent.push(batch);
        if (!batch.dryRun && options.holdCommit !== undefined) await options.holdCommit;
        if (!batch.dryRun) committed = true;
        return json((options.batch ?? passed)(batch));
      }
      if (url.includes('/value-readers')) return json(options.readers ?? { total: 0, mayRead: 0, namesShown: true, items: [] });
      if (url.includes('/definition')) {
        const withUnit = { ...definition, fields: [...definition.fields, fieldDto(14, 'UNIT', 'Unit', 'Unit', false)] };
        return json({ ...(options.units === undefined ? definition : withUnit), isArchived: options.archived === true });
      }
      if (url.includes('/api/v1/registries/FLARE/rows')) {
        if (options.lookupStatus !== undefined && options.lookupStatus >= 400) {
          return new Response(JSON.stringify({ title: 'Forbidden', status: options.lookupStatus, errorCode: 'ECR-AUTH-0403' }), {
            status: options.lookupStatus,
            headers: { 'Content-Type': 'application/problem+json' },
          });
        }
        if (options.lookupPage !== undefined) {
          return json(options.lookupPage(new URL(url, 'http://localhost').searchParams.get('cursor')));
        }
        return json({ items: [{ ...storedRows[0], id: 162, code: 'S162', display: '1D-2 · HP Separator Gas', values: {} }], nextCursor: null, totalCount: 1 });
      }
      if (url.includes('/rows')) {
        if (committed && options.holdRowsAfterCommit !== undefined) await options.holdRowsAfterCommit;
        const ids = new URL(url, 'http://localhost').searchParams.getAll('id');
        const items = (options.rowsNow?.() ?? options.rows ?? storedRows).filter((r) => ids.length === 0 || ids.includes(String(r.id)));
        return json({ items, nextCursor: null, totalCount: items.length });
      }
      if (url.endsWith('/api/v1/registries')) return json(options.archived === true ? registries.filter((r) => r.id !== definition.id) : registries);
      if (url.includes('/api/v1/units')) return json(options.units ?? []);

      return json(null);
    }),
  );

  return sent;
}

export function showDataPage(client = new QueryClient({ defaultOptions: { queries: { retry: false } } })): RenderResult {

  return render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/registries/FLARE_CASE/entries']}>
          <Routes>
            <Route path="/admin/registries/:code/entries" element={<RegistryDataPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}
