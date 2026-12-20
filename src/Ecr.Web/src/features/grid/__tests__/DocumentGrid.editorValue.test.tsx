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
 * The cell editor opens with the value the person SEES (`U-24`).
 *
 * ⛔ What was broken. The screen showed `610.5291`, and a double click opened a field with
 * `610.5291000000000000` — the `decimal(34,16)` storage record — with the cursor at
 * the end. Anything typed went AFTER sixteen zeros: on the live stand
 * `123` gave `931.9250000000000000123`, and the server "accepted" it.
 *
 * ⚠ Where the editor gets its text — verified in the package code, not assumed:
 * `revogr-overlay-selection.js` opens `revogr-edit` with the value
 * `editCell.val || getCellData(rowDataModel(y, x).value)`. `editCell.val`
 * non-empty only when editing was started by TYPING a character (then the character
 * replaces the content, and this defect does not occur). Double click, F2 and Enter carry an
 * empty `val` — i.e. all three paths take the text from the ROW MODEL built
 * by `gridRows`. This is exactly what the stub below returns in `data-editor`.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    columns?: ColumnRegular[];
    source?: Record<string, unknown>[];
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => {
    const r1 = (props.source ?? []).find((model) => model.__rowKey === 'r1') ?? {};
    const fire = (val: string) =>
      props.onAfteredit?.({ detail: { prop: 'C1', model: r1, val } });

    // What `revogr-edit` will receive as the field text for an empty `editCell.val`.
    const editorText = (value: unknown) => (value === null || value === undefined ? '' : String(value));

    return (
      <div data-testid="revogrid-stub">
        {(props.source ?? []).map((model) =>
          (props.columns ?? []).map((column) => {
            const prop = String(column.prop);

            return (
              <span
                key={`${String(model.__rowKey)}:${prop}`}
                data-testid={`cell-${String(model.__rowKey)}-${prop}`}
                data-editor={editorText(model[prop])}
                data-editor-type={typeof model[prop]}
              />
            );
          }),
        )}
        {/* Opened the editor (double click / F2) and closed it with Enter, changing nothing. */}
        <button type="button" onClick={() => fire(editorText(r1.C1))}>
          commit-unchanged
        </button>
        {/* Opened the editor and appended "123" at the end — the cursor is there, as in Excel. */}
        <button type="button" onClick={() => fire(`${editorText(r1.C1)}123`)}>
          append-123
        </button>
      </div>
    );
  },
}));

function column(code: string, ordinal: number, overrides: Partial<ColumnDto> = {}): ColumnDto {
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
    scale: 4,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      // Exactly what was measured on the stand: `decimal(34,16)` with scale 4.
      column('C1', 0),
      // A formula output with a significant digit BEYOND `scale` (`U-05`): it must stay.
      column('C2', 1, { dataType: 'Formula', scale: 2, isReadOnly: true }),
      // An integer column travels as a JSON number — the editor takes it as is.
      column('C3', 2, { dataType: 'Int', scale: null }),
      // A text column with "numeric" text — not touched at all.
      column('C4', 3, { dataType: 'String', scale: null }),
      // A non-decimal in a numeric column that the server has not yet rejected.
      column('C5', 4),
      // A value ≥ 1000: display would give `1,234.5000` — grouping and format zeros.
      column('C6', 5),
    ],
    rows: [
      {
        cells: {
          C1: '610.5291000000000000',
          C2: '1.0050000000000000',
          C3: 4242,
          C4: '0012.5000',
          C5: 'н/д',
          C6: '1234.5000000000000000',
        },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: 'v1',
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

async function editorOf(code: string): Promise<HTMLElement> {
  return screen.findByTestId(`cell-r1-${code}`);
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

describe('редактор відкривається з показаним значенням, не із записом сховища (U-24)', () => {
  it('«610.5291000000000000» → у полі «610.5291»', async () => {
    mockServer();
    show();

    expect((await editorOf('C1')).getAttribute('data-editor')).toBe('610.5291');
  });

  it('без групування розрядів і без нулів формату: це поле вводу, не показ', async () => {
    mockServer();
    show();

    // The display of this cell is `1,234.5000` (scale 4). Neither `,` goes into the field (`coerce`
    // would read it as a decimal comma) nor padding to scale —
    // otherwise typing would again go after zeros, just three, not
    // twelve.
    expect((await editorOf('C6')).getAttribute('data-editor')).toBe('1234.5');
  });

  it('значущий знак понад scale (вихід формули) НЕ губиться', async () => {
    mockServer();
    show();

    // `scale` = 2, the value has a third significant digit — it is genuine.
    expect((await editorOf('C2')).getAttribute('data-editor')).toBe('1.005');
  });

  it('дзеркала: ціле лишається числом, текст і недесяткове — як є', async () => {
    mockServer();
    show();

    const int = await editorOf('C3');
    expect(int.getAttribute('data-editor')).toBe('4242');
    expect(int.getAttribute('data-editor-type')).toBe('number');

    expect((await editorOf('C4')).getAttribute('data-editor')).toBe('0012.5000');
    expect((await editorOf('C5')).getAttribute('data-editor')).toBe('н/д');
  });
});

describe('редагування від показаного значення (U-24)', () => {
  it('дописане в кінець «123» дає «610.5291123», а не «610.5291000000000000123»', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'append-123' }));

    await waitFor(() => expect(patched).toHaveLength(1), { timeout: 5000 });
    expect(patched[0]?.cells[0]).toMatchObject({ columnCode: 'C1', value: '610.5291123' });
  });

  it('⛔ відкрив і закрив редактор без правки — жодного PATCH', async () => {
    /*
     * RevoGrid reports `afteredit` on every exit from the editor with Enter,
     * whether the text changed or not. After this change the field text (`610.5291`) and
     * the slice value (`610.5291000000000000`) differ in NOTATION — and exactly this
     * would turn into a phantom edit if the comparison were textual.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'commit-unchanged' }));

    // The autosave window is 500 ms of quiet; we wait three times longer.
    await new Promise((resolve) => setTimeout(resolve, 1500));

    expect(patched).toHaveLength(0);
  });
});
