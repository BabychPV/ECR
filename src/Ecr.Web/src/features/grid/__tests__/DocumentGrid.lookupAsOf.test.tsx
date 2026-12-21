import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';

/**
 * `GET …/registries/{code}/entries` for the grid's Lookup column — `asOf` only
 * for a TEMPORAL registry, and specifically the document's PERIOD END date, not
 * "today" (`GetRegistryEntriesHandler.cs`, the same PR).
 *
 * ⛔ Live-run defect: the server's `asOf` check was UNCONDITIONAL, and
 * no client Lookup picker ever sent it — so it rejected with
 * `422` for EVERY registry, including non-temporal ones (for example
 * Substance). `DocumentGrid.lookupError.test.tsx` (the neighbouring suite) did not
 * catch this: the registry there has no `isTemporal` (`undefined`), and no check
 * looked at the request string itself.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

/** Period — September 2026: end `2026-09-30`, the last day of the month. */
const PeriodKey = 202609;
const ExpectedPeriodEnd = '2026-09-30';

/**
 * Quarterly Q2 2026: key `202602`, but the end is `2026-06-30` (D1-02).
 * `YYYYMM` arithmetic would give `2026-02-28`.
 */
const QuarterKey = 202602;
const QuarterEnd = '2026-06-30';

function sliceFixture(periodKey: number = PeriodKey): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey,
    tableInstanceId: 1,
    columns: [
      {
        code: 'SRC',
        dataType: 'Lookup',
        defaultValue: null,
        displayFormat: null,
        header: 'Джерело',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: 42,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { SRC: null },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowKind: 'Item',
        rowVersion: 'v1',
      },
    ],
  };
}

/** Every GET `…/entries`: the raw query string (without `?`), or `null` — none. */
const entriesRequests: (string | null)[] = [];

function mockServer(isTemporal: boolean): void {
  entriesRequests.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const [path, query] = url.split('?');

      if (path?.endsWith('/api/v1/registries') === true) {
        return new Response(
          JSON.stringify([{ id: 42, code: 'SOURCES', nameL10n: { values: {} }, isTemporal }]),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (path?.includes('/api/v1/registries/') === true && path.endsWith('/entries')) {
        entriesRequests.push(query ?? null);
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(periodKey: number = PeriodKey, periodEnd: string | null = ExpectedPeriodEnd): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={periodKey}
          periodEnd={periodEnd}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: asOf у запиті записів довідника Lookup-колонки', () => {
  it('нетемпоральний довідник — запит БЕЗ query-параметра asOf', async () => {
    mockServer(false);
    show();

    await screen.findByTestId('revogrid-stub');

    await waitFor(() => expect(entriesRequests.length).toBeGreaterThan(0));

    expect(entriesRequests[0]).toBeNull();
  });

  it('темпоральний довідник — запит несе asOf кінця ПЕРІОДУ документа, не «сьогодні»', async () => {
    mockServer(true);
    show();

    await screen.findByTestId('revogrid-stub');

    await waitFor(() => expect(entriesRequests.length).toBeGreaterThan(0));

    // ⛔ Mutation proof: remove the `isTemporal` gate before `asOf` in
    // `DocumentGrid.tsx` (leave `null` always) — this line goes red: for a
    // temporal registry the request stays without the parameter.
    //
    // ⚠ Specifically the period END (`2026-09-30`), not the test's current system
    // date: if `DocumentGrid` counted "today" instead of the document's period
    // date, this comparison would fail on any day except September 30.
    expect(entriesRequests[0]).toBe(`asOf=${ExpectedPeriodEnd}`);
  });

  it('квартальний документ — asOf це PeriodEnd із календаря, а не YYYYMM з periodKey (D1-02)', async () => {
    mockServer(true);
    show(QuarterKey, QuarterEnd);

    await screen.findByTestId('revogrid-stub');

    await waitFor(() => expect(entriesRequests.length).toBeGreaterThan(0));

    // ⛔ Mutation proof: bring back deriving the date from `periodKey` — the request
    // will go with `asOf=2026-02-28`, and PATCH will reject the selection on 2026-06-30.
    expect(entriesRequests[0]).toBe(`asOf=${QuarterEnd}`);
  });
});

/**
 * P-1201-VERIFY-LIVE (AC-1): a reader without global `Registry.View` (project deputy) — targets and entries via the document,
 * the date is the same. Mutation proof: always the general list (`lookupTargetsQuery()`) — a 403 banner, no entries.
 */
describe('DocumentGrid: право на довідник з ролі на проєкт документа', () => {
  it('цілі — `?documentId=`, записи — `asOf` і `accessDocumentId`; банера прав немає', async () => {
    const asked: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        const json = (body: unknown, status = 200): Response =>
          new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
        if (url.endsWith('/api/v1/me')) return json({ permissions: ['Document.View'] });
        if (url.includes('/api/v1/registries')) asked.push(url.slice(url.indexOf('/api/v1/registries')));
        if (url.endsWith('/api/v1/registries?includePermitHeaders=true')) {
          return json({ title: 'Forbidden', status: 403, errorCode: 'ECR-AUTH-0403', correlationId: 'c' }, 403);
        }
        if (url.includes('/api/v1/registries?')) return json([{ id: 42, code: 'SOURCES', nameL10n: { values: {} }, isTemporal: true }]);
        if (url.includes('/entries')) return json([{ id: 7, code: 'RUN', display: 'Running' }]);

        return json(sliceFixture());
      }),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['me'], { permissions: ['Document.View'] });
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={1}
            periodKey={PeriodKey}
            periodEnd={ExpectedPeriodEnd}
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await screen.findByTestId('revogrid-stub');
    await waitFor(() =>
      expect(asked).toEqual([
        '/api/v1/registries?includePermitHeaders=true&documentId=1',
        `/api/v1/registries/SOURCES/entries?asOf=${ExpectedPeriodEnd}&accessDocumentId=1`,
      ]),
    );
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

/**
 * D1-06: a registry that is a PART of a composition with a temporal parent is itself non-temporal, but the server requires `asOf`
 * (`422 err.ECR-REQ-0422.asOfRequired`) — the client sent the date only for `isTemporal`, and the picker stayed empty.
 */
describe('DocumentGrid: asOf для частини композиції з темпоральним батьком (D1-06)', () => {
  const requests: (string | null)[] = [];

  function mockCompositionServer(): void {
    requests.length = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        const [path, query] = url.split('?');

        if (path?.endsWith('/api/v1/registries') === true) {
          // `isTemporal: false` — as in the registry list: only the parent is temporal.
          return new Response(JSON.stringify([{ id: 42, code: 'PARTS', nameL10n: { values: {} }, isTemporal: false }]), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        if (path?.includes('/api/v1/registries/') === true && path.endsWith('/entries')) {
          requests.push(query ?? null);
          if (query === undefined) {
            return new Response(
              JSON.stringify({
                title: 'asOf required',
                status: 422,
                errorCode: 'ECR-REQ-0422',
                correlationId: 'c1',
                messageKey: 'err.ECR-REQ-0422.asOfRequired',
                parameter: 'asOf',
              }),
              { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
            );
          }

          return new Response(JSON.stringify([{ id: 1, code: 'P1', display: 'Part 1' }]), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        return new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
  }

  it('422 asOfRequired для «нетемпорального» довідника → повтор із asOf кінця періоду, помилки немає', async () => {
    mockCompositionServer();
    show();

    await screen.findByTestId('revogrid-stub');

    // ⛔ Mutation: remove the `isAsOfRequired` branch in `queryFn` — the request stays without `asOf` (and the only one).
    await waitFor(() => expect(requests).toContain(`asOf=${ExpectedPeriodEnd}`));
    expect(requests[0]).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('запам’ятовано: наступна сітка того ж довідника одразу питає з asOf (без другої відмови)', async () => {
    mockCompositionServer();
    show();
    await waitFor(() => expect(requests).toContain(`asOf=${ExpectedPeriodEnd}`));
    cleanup();

    requests.length = 0;
    show();

    await waitFor(() => expect(requests.length).toBeGreaterThan(0));
    expect(requests.every((query) => query === `asOf=${ExpectedPeriodEnd}`)).toBe(true);
  });
});
