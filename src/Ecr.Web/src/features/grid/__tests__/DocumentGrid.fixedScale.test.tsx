import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { DefaultLanguage, setLanguage } from '@/shared/i18n';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * Cell format by the column's `scale`: `1.5` at `scale = 4` is DISPLAYED as
 * `1.5000` (like a cell format in Excel), but the editor and the PATCH body see `1.5`.
 *
 * ⚠ The RevoGrid stub draws the display via the product `cellTemplate`, and next to it
 * the raw model value (`data-model`): that is what RevoGrid gives to the cell
 * editor. So "on screen" and "in the editor" are two different sources, as in the library.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    columns?: ColumnRegular[];
    source?: Record<string, unknown>[];
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => (
    <div data-testid="revogrid-stub">
      {(props.source ?? []).map((model) =>
        (props.columns ?? []).map((column) => {
          const prop = String(column.prop);
          const value = model[prop];

          return (
            <span
              key={`${String(model.__rowKey)}:${prop}`}
              data-testid={`cell-${String(model.__rowKey)}-${prop}`}
              data-model={value === null || value === undefined ? '' : String(value)}
            >
              {typeof column.cellTemplate === 'function'
                ? String(
                    column.cellTemplate(
                      (() => null) as never,
                      { value, model, prop } as never,
                      undefined as never,
                    ),
                  )
                : String(value ?? '')}
            </span>
          );
        }),
      )}
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '1.5' } })
        }
      >
        edit-r1-C1
      </button>
    </div>
  ),
}));

function column(code: string, ordinal: number, scale: number | null): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    scale,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    // C1 — scale 4; C2 — no scale (mirror: no padding).
    // C3 — `Formula` with scale 2: the display is rounded, the model is not.
    columns: [
      column('C1', 0, 4),
      column('C2', 1, null),
      { ...column('C3', 2, 2), dataType: 'Formula', isReadOnly: true },
    ],
    rows: [
      {
        cells: { C1: '2.0000000000', C2: '1.5000000000', C3: '1.0050000000' },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: 'v1',
        rowKind: 'Item',
      },
      {
        cells: { C1: null, C2: null },
        isOrphaned: false,
        label: null,
        ordinal: 1,
        rowKey: 'r2',
        rowVersion: 'v2',
        rowKind: 'Item',
      },
    ],
  };
}

const patched: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] = [];

function mockServer(): void {
  patched.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const body = JSON.parse(String(init.body)) as {
          rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[];
        };
        patched.push(...body.rows);

        return Promise.resolve(
          new Response(JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      return Promise.resolve(
        new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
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
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

beforeEach(() => {
  setLanguage('en');
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  setLanguage(DefaultLanguage);
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('формат комірки: scale = 4', () => {
  it('ввід «1.5» — на екрані «1.5000», у редакторі й у PATCH — «1.5»', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'edit-r1-C1' }));

    await waitFor(() => expect(screen.getByTestId('cell-r1-C1').textContent).toBe('1.5000'));

    // The RevoGrid editor opens from the raw model value — without zeros.
    expect(screen.getByTestId('cell-r1-C1').getAttribute('data-model')).toBe('1.5');

    await waitFor(() => expect(patched).toHaveLength(1), { timeout: 5000 });
    // ⛔ Display zeros do not go on the wire.
    expect(patched[0]?.cells[0]?.value).toBe('1.5');
  });

  it('серверне «2.0000000000» показується як «2.0000»', async () => {
    mockServer();
    show();

    expect((await screen.findByTestId('cell-r1-C1')).textContent).toBe('2.0000');
  });

  it('порожня комірка — порожньо, не «0.0000»', async () => {
    mockServer();
    show();

    expect((await screen.findByTestId('cell-r2-C1')).textContent).toBe('');
  });

  it('Formula, scale 2: «1.005» показано повністю, а не обрізано до «1.01»', async () => {
    /*
     * ✒ 2026-09-23 (`U-05`): `scale` is the LOWER bound of presentation
     * (zero padding), not the upper one. The server checks the scale
     * only for `Decimal` (`ColumnDef.Validate` item 7), so the output of
     * `Formula`/`Calculated` legitimately carries a longer fraction — and these are significant
     * digits of emissions data, not noise.
     */
    mockServer();
    show();

    const cell = await screen.findByTestId('cell-r1-C3');

    expect(cell.textContent).toBe('1.005');
    // ✎ `U-24`: the model (and with it the editor field) is the canonical form without
    // the store's trailing zeros, not `1.0050000000`. The significant third digit
    // stays: the canon trims zeros, not digits.
    expect(cell.getAttribute('data-model')).toBe('1.005');
  });

  it('дзеркало: колонка без scale нулями не доповнюється', async () => {
    mockServer();
    show();

    expect((await screen.findByTestId('cell-r1-C2')).textContent).toBe('1.5');
  });
});
