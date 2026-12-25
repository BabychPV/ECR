import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { DefaultLanguage, setLanguage } from '@/shared/i18n';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';
import { MemoryRouter } from 'react-router-dom';
import { NoticeLine } from '@/features/documents/notices/NoticeLine';
import { resetNotices } from '@/features/documents/notices/noticeStore';

/**
 * `decimal` arrives as a STRING (commit `e470777a`) - the whole path: server response
 * -> grid model -> screen, and input -> `PATCH` body.
 *
 * ⚠ Why a component test anyway, even though the pure logic is already verified
 * separately (`decimalCells.test.ts`): it was the JOINT between the three layers that was the place of
 * loss - the slice returned a string, `coerce` turned it into a `double`, and the display
 * drew what was left. Each layer on its own looked correct.
 *
 * ⛔ `RevoGrid` is replaced - as in the rest of the grid tests (the real web component
 * only gets in the way in jsdom). But the stub does NOT invent the display: it calls
 * the `cellTemplate` of the columns built by the product `gridColumns`, and
 * `onAfteredit` with the same `detail` the library sends. Otherwise "on screen"
 * would mean "in my test".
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

          // ⚠ Both the display and the cell STATE come from the product columns and are not
          // invented by the stub: `cellTemplate` draws the value, and
          // `cellProperties` provides `data-cell-state` - the same attribute from which
          // the rest of the grid tests read the unsaved-edit marker.
          const cellProps =
            typeof column.cellProperties === 'function'
              ? ((column.cellProperties({ model } as never) ?? {}) as Record<string, unknown>)
              : {};

          const state = cellProps['data-cell-state'];

          return (
            <span
              key={`${String(model.__rowKey)}:${prop}`}
              data-testid={`cell-${String(model.__rowKey)}-${prop}`}
              data-cell-state={typeof state === 'string' ? state : undefined}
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
          props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r2' }, val: '5' } })
        }
      >
        edit-r2-C1-5
      </button>
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r2' }, val: '7' } })
        }
      >
        edit-r2-C1-7
      </button>
    </div>
  ),
}));

/**
 * A value that a `double` is GUARANTEED to corrupt, and what it turns it into.
 *
 * ⛔ Not just any "16 digits": `String(Number('1.2345678901234567'))` returns
 * the same string, and the mutation "pass through `Number`" would stay GREEN. Here there are
 * twenty significant digits; a separate assertion below pins the fact of corruption itself.
 */
const Twenty = '1234.1234567890123456';
const TwentyThroughDouble = '1234.1234567890124';

function column(code: string, ordinal: number, scale: number): ColumnDto {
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

/**
 * A slice exactly as the server NOW returns it: all `decimal`s are strings at
 * the column scale, with trailing zeros.
 */
function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1', 0, 16), column('C2', 1, 2)],
    rows: [
      {
        cells: { C1: Twenty, C2: '12.3400000000' },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: 'v1',
        rowKind: 'Item',
      },
      {
        cells: { C1: '5.0000000000', C2: '0.0000000000' },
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

/** Bodies of the sent `PATCH`es. */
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

function show(withNoticeLine = false): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter>
      {withNoticeLine && <NoticeLine />}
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
      </MemoryRouter>
    </MantineProvider>,
  );
}

function clipboard(text: string): {
  clipboardData: { getData: () => string; setData: ReturnType<typeof vi.fn> };
} {
  return { clipboardData: { getData: () => text, setData: vi.fn() } };
}

/**
 * Cell state as the operator sees it; `null` - none.
 *
 * ⚠ Exactly `data-cell-state` is read, not a class or a colour: the rest of
 * the grid tests do the same (`FR-14.18`), and so the assertion does not depend on the palette.
 */
function cellState(testId: string): string | null {
  return screen.getByTestId(testId).getAttribute('data-cell-state');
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

describe('А: значення з відповіді доходить до екрана без втрати знаків', () => {
  it('замір: Number(...) на цьому вході ТАКИ псує значення', () => {
    // ⛔ Without this assertion the next one would prove less than it promises.
    expect(String(Number(Twenty))).toBe(TwentyThroughDouble);
  });

  it('усі двадцять цифр намальовані повністю', async () => {
    mockServer();
    show();

    const cell = await screen.findByTestId('cell-r1-C1');

    /*
     * ⛔ Mutation boundary. Any `Number(...)` on the "response -> screen" path
     * would give `1,234.1234567890124` - three digits shorter, and no trace in
     * the console. So the comparison of STRINGS is exact: `toContain('1,234.12')` would be
     * green even with the tail lost.
     */
    expect(cell.textContent?.replace(/[   ]/g, ' ')).toBe(
      '1,234.1234567890123456',
    );
  });

  it('Г: хвіст сервера (10 знаків) зрізається до формату колонки (scale)', async () => {
    mockServer();
    show();

    // ✎ 2026-09-22, deliberate change: this used to be "5" and "0" - the display
    // cut ALL trailing zeros. Now the number of digits is a cell configuration
    // (like a format in Excel): a column with `scale = N` shows exactly N digits
    // (`DocumentGrid.fixedScale.test.tsx`). The server tail `.0000000000`
    // (10 digits) still does not leak through: C1 has scale 16, C2 - 2.
    // ✎ 2026-11-02, human decision ("yes, the 6-digit limit is fine"): scale > 6 - storage
    // precision, not a format; C1 (scale 16) shows the shortest exact notation "5".
    expect((await screen.findByTestId('cell-r2-C1')).textContent).toBe('5');
    expect((await screen.findByTestId('cell-r1-C2')).textContent).toBe('12.34');
    expect((await screen.findByTestId('cell-r2-C2')).textContent).toBe('0.00');
  });
});

describe('Ctrl+C: у буфер іде число, а не число з хвостом нулів', () => {
  it('копія придатна для вставки назад в Excel', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    await screen.findByTestId('cell-r2-C2');
    // Both rows, both columns: with nothing chosen there is no copy.
    act(() => {
      stub.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: { x: 0, y: 0 }, end: { x: 0, y: 0 } } }));
      stub.dispatchEvent(new CustomEvent('setrange', { bubbles: true, detail: { type: 'rgRow', x: 0, x1: 1, y: 0, y1: 1 } }));
    });
    const event = clipboard('');
    fireEvent.copy(stub, event);

    /*
     * ⛔ `String(row.cells[...])` would put `5.0000000000` and `0.0000000000` here
     * - into EVERY cell of the sheet that the operator then opens in Excel. The number
     * is the same, the sheet unreadable.
     *
     * ⚠ And at the same time NOT `formatDecimal`: digit grouping (`1 234,12…`)
     * would be read by Excel as text, i.e. the copy would stop being a copy.
     */
    expect(event.clipboardData.setData).toHaveBeenCalledWith(
      'text/plain',
      `${Twenty}\t12.34\n5\t0\n`,
    );
  });
});

describe('Б: комірка не лишається брудною', () => {
  it('ввід «5» поверх серверного «5.0000000000» позначки НЕ ставить', async () => {
    /*
     * ⛔ The essence of the requirement. Row `r2` contains `"5.0000000000"`, the operator sees `5`
     * (see Г above) and types `5`; RevoGrid reports `afteredit` on every
     * exit from the editor, whether the text changed or not. Comparing the TEXT would call this
     * an edit - and the cell would get an unsaved marker out of thin air,
     * and the "changed cells: N" counter would show work that never
     * happened.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    expect(cellState('cell-r2-C1')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'edit-r2-C1-5' }));

    await waitFor(() => expect(cellState('cell-r2-C1')).toBeNull());
    expect(patched).toHaveLength(0);
  });

  it('справжня зміна значення позначку ставить і після збереження знімає', async () => {
    /*
     * ⚠ The mirror of the previous one: without it that one would be green even on code that
     * notices NO edit at all. And at the same time the second half of the requirement - the marker
     * must DISAPPEAR once the server has responded.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'edit-r2-C1-7' }));

    await waitFor(() => expect(cellState('cell-r2-C1')).toBe('dirty'));

    // Autosave sends a batch after 500 ms of quiet.
    await waitFor(() => expect(patched).toHaveLength(1), { timeout: 5000 });
    expect(patched[0]?.cells[0]?.value).toBe('7');

    await waitFor(() => expect(cellState('cell-r2-C1')).toBeNull(), { timeout: 5000 });
  });
});

describe('В: вставка шле на сервер РІВНО той рядок, що показано', () => {
  it('16 знаків із буфера доходять до тіла запиту без double', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');

    // The scale of `C1` is 16, and the buffer has 17 fractional digits: rounding WILL fire, i.e.
    // exactly the branch where `Number(fixed)` used to be is verified.
    fireEvent.paste(stub, clipboard('1234.12345678901234567\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    /*
     * ⛔ Mutation boundary. Until 2026-09-21 the send boundary had
     * `Number(fixed)`, and the request body ended up with `1234.1234567890124` - a different
     * number than the one shown to the operator. `toBe` over a STRING: `toBeCloseTo` would
     * notice nothing here.
     */
    expect(patched[0]?.cells[0]?.value).toBe('1234.1234567890123457');
    expect(typeof patched[0]?.cells[0]?.value).toBe('string');
    expect(String(Number(patched[0]?.cells[0]?.value))).toBe(TwentyThroughDouble);
  });

  it('значення в межах масштабу теж їде рядком, а не числом', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.paste(stub, clipboard(`${Twenty}\n`));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⚠ Here `roundToScale` returns `null` (16 digits at scale 16), so the
    // value goes via `coerce` - the second of the two paste branches. Both
    // must deliver the same string.
    expect(patched[0]?.cells[0]?.value).toBe(Twenty);
  });

  it('значення поза масштабом округлюється рядково й тим самим рядком їде', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');

    // Column `C2` has scale 2; the default anchor is the table corner, so
    // we paste two columns and look at the second.
    fireEvent.paste(stub, clipboard('1\t12.345\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    const c2 = patched[0]?.cells.find((cell) => cell.columnCode === 'C2');

    // Half away from zero - as on the server (`MidpointRounding.AwayFromZero`).
    expect(c2?.value).toBe('12.35');
    expect(typeof c2?.value).toBe('string');
  });

  it('перелік «округлено» показує той самий рядок, що пішов на сервер', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.paste(stub, clipboard('1\t12.345\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⚠ "Never round silently anywhere" (`FR-9.16c`): the operator sees
    // the list, and it must contain exactly what went out. We look for the button by
    // catalog key - in a test run the catalog is not loaded, and `t()`
    // returns the key itself.
    fireEvent.click(await screen.findByRole('button', { name: /roundedShow|Show|Показ/u }));
    expect(await screen.findByText(/12\.345 → 12\.35/u)).toBeTruthy();
  });

  it('L1-5 (DOCUX BUG-8): «Rounded N value(s)» закривається хрестиком; наступна вставка з округленням показує знову', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.paste(stub, clipboard('1\t12.345\n'));
    await waitFor(() => expect(patched).toHaveLength(1));

    const notice = await screen.findByTestId('grid-rounded-notice');
    fireEvent.click(notice.querySelector('button.mantine-Alert-closeButton') as HTMLElement);
    await waitFor(() => expect(screen.queryByTestId('grid-rounded-notice')).toBeNull());

    fireEvent.paste(stub, clipboard('1\t2.555\n'));
    expect(await screen.findByTestId('grid-rounded-notice')).toBeTruthy();
  });

  it('DOCUX L7: на сторінці (є рядок повідомлень) «Rounded» — у рядку над сіткою з «Show the list» і хрестиком, не банером у сітці', async () => {
    mockServer();
    show(true);

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.paste(stub, clipboard('1\t12.345\n'));
    await waitFor(() => expect(patched).toHaveLength(1));

    const row = await screen.findByTestId('notice-rounded');
    expect(row.closest('[data-testid="document-notice-line"]')).not.toBeNull();
    expect(screen.queryByTestId('grid-rounded-notice')).toBeNull();
    fireEvent.click(row.querySelector('button[aria-label]') as HTMLElement);
    await waitFor(() => expect(screen.queryByTestId('notice-rounded')).toBeNull());
    resetNotices();
  });
});

