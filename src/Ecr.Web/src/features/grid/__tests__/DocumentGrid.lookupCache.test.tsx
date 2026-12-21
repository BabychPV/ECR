import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, focusManager } from '@tanstack/react-query';
import type { ReactElement } from 'react';
import type { TableSliceDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGridView } from '../DocumentGrid';

/**
 * Grid perf: Lookup registry entries (`GET …/registries/{code}/entries`, up to
 * 50 thousand records) are not re-downloaded on every return to the tab, and
 * the grid `columns` are not rebuilt on every render.
 *
 * ⚠ The application default (`app/queryClient.ts`) is `staleTime` 30 s and
 * focus refetch enabled; the test client reproduces exactly that, otherwise the proof
 * would measure the wrong configuration.
 */

/** The last `columns` that `DocumentGrid` gave the grid, one per stub render. */
const columnsSeen: unknown[] = [];

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { columns: unknown }) => {
    columnsSeen.push(props.columns);
    return <div data-testid="revogrid-stub" />;
  },
}));

const PeriodKey = 202609;

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: PeriodKey,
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

let entriesRequests = 0;

function mockServer(): void {
  entriesRequests = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.endsWith('/api/v1/registries')) {
        return new Response(
          JSON.stringify([{ id: 42, code: 'SOURCES', nameL10n: { values: {} }, isTemporal: false }]),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (path.includes('/api/v1/registries/') && path.endsWith('/entries')) {
        entriesRequests += 1;
        return new Response(
          JSON.stringify([
            { id: 7, code: 'A', display: 'Котельня', parentEntryId: null, validFrom: null, validTo: null },
          ]),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function appLikeClient(): QueryClient {
  return new QueryClient({
    defaultOptions: { queries: { retry: false, staleTime: 30_000, refetchOnWindowFocus: true } },
  });
}

/**
 * A new element each time: `rerender` takes the grid through a full render. Without `memo` (`DocumentGridView`):
 * `memo` would skip the render for the same props, while the test checks `columns` stability precisely on a full render.
 */
function grid(client: QueryClient): ReactElement {
  return (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGridView
          key="grid"
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={PeriodKey}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>
  );
}

/**
 * "The person returned to the tab after `elapsedMs`": the TanStack clock
 * (`Date.now`) is shifted forward, focus is removed and returned, and the refetch is given time
 * to start and finish, if there were one.
 */
async function focusAfter(elapsedMs: number): Promise<void> {
  const later = Date.now() + elapsedMs;
  vi.spyOn(Date, 'now').mockReturnValue(later);

  act(() => {
    focusManager.setFocused(false);
    focusManager.setFocused(true);
  });

  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 50));
  });
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  focusManager.setFocused(undefined);
  columnsSeen.length = 0;
});

describe('DocumentGrid: кеш записів Lookup-довідників', () => {
  it('повернення у вкладку після 30 с — жодного нового запиту entries', async () => {
    mockServer();
    const client = appLikeClient();
    render(grid(client));

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(entriesRequests).toBe(1));

    // More time passed than the application default `staleTime` (30 s).
    await focusAfter(31_000);

    // ⛔ Mutation proof: return the `staleTime` of the entries queries in
    // `DocumentGrid.tsx` to the 30 s default and here it becomes 2.
    expect(entriesRequests).toBe(1);
  });

  it('повернення у вкладку після > 5 хв — рівно один новий запит entries', async () => {
    mockServer();
    const client = appLikeClient();
    render(grid(client));

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(entriesRequests).toBe(1));

    await focusAfter(5 * 60_000 + 1_000);

    // ⛔ Mutation proof: `staleTime: Infinity` (or
    // `refetchOnWindowFocus: false`) leaves 1 here: a stale registry
    // would never refresh without reopening the document.
    expect(entriesRequests).toBe(2);
  });

  it('інвалідація ключа довідника (мутація записів) — дані все ж перезапитуються', async () => {
    mockServer();
    const client = appLikeClient();
    render(grid(client));

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(entriesRequests).toBe(1));

    await act(async () => {
      await client.invalidateQueries({ queryKey: queryKeys.registries.entries('SOURCES') });
    });

    expect(entriesRequests).toBe(2);
  });

  it('повторний рендер без зміни даних — `columns` сітки той самий обʼєкт', async () => {
    mockServer();
    const client = appLikeClient();
    const view = render(grid(client));

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(entriesRequests).toBe(1));
    // Wait until the grid receives a column with the already loaded registry.
    await waitFor(() => expect(client.isFetching()).toBe(0));

    const before = columnsSeen.at(-1);
    const rendersBefore = columnsSeen.length;

    view.rerender(grid(client));

    expect(columnsSeen.length).toBeGreaterThan(rendersBefore);
    // ⛔ Mutation proof: remove `combine` from `useQueries` of the registry
    // records: the results array is new on every render, and with it a new
    // `Map` and new `columns`.
    expect(columnsSeen.at(-1)).toBe(before);
  });
});
