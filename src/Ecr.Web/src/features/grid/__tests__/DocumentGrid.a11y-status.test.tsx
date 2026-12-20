import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import type { SaveStatus } from '../useCellPatch';
import { cancelAutosave } from '../autosave';
import { discardPendingEdit, openDocument, putPendingEdit, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * Q-264 (High): the grid autosave indicator is the ONLY status element
 * of the app that changed text without `aria-live`/`role`, unlike
 * `RouteAnnouncer` (`role="status" aria-live="polite"`), `AsyncBoundary`
 * (`role="status" aria-busy="true"`) or Mantine `Alert` (`role="alert"`
 * is built in).
 *
 * ⛔ The grid is keyboard-driven, with Excel-like navigation: the operator immediately tabs out of
 * the cell without looking at the toolbar. Without `aria-live`, a screen reader NEVER announces "saving", "saved" or (worst)
 * "save failed" — a failure reads as silence, and compliance report data
 * is silently lost from the point of view of a user
 * who relies on the screen reader.
 *
 * RevoGrid is replaced with a stub: the grid itself (keyboard navigation, paste,
 * undo) is already covered by `clipboard.test.ts`/`undo.test.ts`/`permissions.test.ts` —
 * here ONLY the accessibility of the status indicator in the toolbar is checked,
 * and the real RevoGrid web component in jsdom would only get in the way.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

let mockStatus: SaveStatus = 'idle';

vi.mock('@/features/grid/useCellPatch', async () => {
  const actual = await vi.importActual<typeof import('@/features/grid/useCellPatch')>('@/features/grid/useCellPatch');
  return {
    ...actual,
    useCellPatch: () => ({
      patch: vi.fn(),
      rowVersions: {},
      isPending: false,
      conflicts: [],
      status: mockStatus,

      // ⚠ `BE-05`: there is nothing to follow — the subject of THIS file is only the autosave
      // indicator. With a non-empty identifier a second
      // `role="status"` (the recalculation row) would appear alongside, and `getByRole('status')` below
      // would fail on "multiple elements found" — over a fact Q-264
      // has nothing to do with.
      recalculationJobId: null,
    }),
  };
});

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202601,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1',
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'Колонка 1',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { C1: 1 },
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

function mockSliceFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202601}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  // ⛔ `D14-12`: the edit store is module-level — it outlives the end of the test, as does the
  // batch scheduled by the debounce.
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  mockStatus = 'idle';
});

describe('DocumentGrid: доступність індикатора автозбереження (Q-264)', () => {
  it('"зберігається" — role="status" + aria-live="polite"', async () => {
    mockStatus = 'saving';
    mockSliceFetch();
    show();

    // ⚠ Wait until the `AsyncBoundary` loader disappears (it also draws
    // `role="status"` for the loading state, `#146` in AsyncBoundary.tsx) —
    // otherwise `findByRole('status')` would catch it, not our indicator.
    await screen.findByTestId('revogrid-stub');

    const indicator = screen.getByRole('status');
    expect(indicator.getAttribute('data-save-status')).toBe('saving');
    expect(indicator.getAttribute('aria-live')).toBe('polite');
  });

  it('"збережено" — role="status" + aria-live="polite"', async () => {
    mockStatus = 'saved';
    mockSliceFetch();
    show();

    await screen.findByTestId('revogrid-stub');

    const indicator = screen.getByRole('status');
    expect(indicator.getAttribute('data-save-status')).toBe('saved');
    expect(indicator.getAttribute('aria-live')).toBe('polite');
  });

  it('помилка збереження — role="alert" (читалка перериває читання, як і будь-яка інша помилка застосунку)', async () => {
    mockStatus = 'error';
    // fx-discard-chip: a real failure always leaves the cell unsaved — the chip is not shown without it.
    openDocument(1);
    putPendingEdit(1, 202601, { rowKey: 'R1', columnCode: 'C1', value: 1, isEmpty: false, baseVersion: 'v1' });
    mockSliceFetch();
    show();

    await screen.findByTestId('revogrid-stub');

    const indicator = screen.getAllByRole('alert').find((el) => el.getAttribute('data-save-status') === 'error');
    expect(indicator).toBeDefined();
  });

  it('після «Discard mine» (комірки не лишилось) чип помилки зникає, хоч статус мутації ще error', async () => {
    mockStatus = 'error';
    openDocument(1);
    putPendingEdit(1, 202601, { rowKey: 'R1', columnCode: 'C1', value: 1, isEmpty: false, baseVersion: 'v1' });
    mockSliceFetch();
    show();
    await screen.findByTestId('revogrid-stub');
    expect(document.querySelector('[data-save-status="error"]')).not.toBeNull();

    act(() => {
      discardPendingEdit(1, 202601, { rowKey: 'R1', columnCode: 'C1' });
    });

    expect(document.querySelector('[data-save-status="error"]')).toBeNull();
  });

  it('idle — індикатора взагалі немає (порожнє місце не привертає уваги)', async () => {
    mockStatus = 'idle';
    mockSliceFetch();
    show();

    await waitFor(() => {
      expect(screen.getByTestId('revogrid-stub')).toBeTruthy();
    });

    expect(screen.queryByRole('status')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
