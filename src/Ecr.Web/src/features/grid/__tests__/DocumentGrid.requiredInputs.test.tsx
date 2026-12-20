import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { allNeedsInput, resetNeedsInput } from '../needsInputStore';

/**
 * ✎ 25.11, live walkthrough (document 100 LAND_UI, table 3.00): the warning "required methodology columns"
 * (`ECR-CALC-0437`, Warn) in the GRID.
 *
 * Before the fix: an expanded `Alert` above the grid (pushing it down), a row for each (row, column, methodology) — 8 rows
 * for 2 columns, a repeat of the same row after every save (`List.Item` keys repeated, and React kept old
 * elements: the header said "4", the list — 131), the server's Ukrainian sentence with the column code.
 *
 * After: a collapsed button in the toolbar (nothing expanded), the list on demand — a row per column with its
 * name, counter = list, a repeated save adds nothing. The RevoGrid stub is as in
 * `DocumentGrid.patchNotices.test.tsx`; texts are keys (`⟦key (params)⟧`), there is no catalog in this test.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() => props.onAfteredit?.({ detail: { prop: 'NAME', model: { __rowKey: 'r1' }, val: `x${String(Math.random())}` } })}
      >
        simulate-edit
      </button>
    </div>
  ),
}));

function column(code: string, header: string, ordinal: number): TableSliceDto['columns'][number] {
  return {
    code,
    dataType: 'String',
    defaultValue: null,
    displayFormat: null,
    header,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: code !== 'NAME',
    lookupRegistryDefId: null,
    ordinal,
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
    columns: [column('NAME', 'Name', 0), column('Land_TypeEquipment', 'Type of equipment', 1), column('Land_TypeFuel', 'Type of fuel', 2)],
    rows: [{ cells: { NAME: 'a' }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Dynamic', rowVersion: 'v1' }],
  };
}

/** Server response BEFORE the fix: a message per methodology, in Ukrainian, with the column code. */
const Legacy = ['ECW_C05_01', 'ECW_C05_02', 'ECW_C05_03', 'ECW_C05_04'].flatMap((methodology) =>
  ['Land_TypeEquipment', 'Land_TypeFuel'].map((columnCode) => ({
    ruleCode: 'ECR-CALC-0437',
    severity: 'Warning',
    message: `Колонка «${columnCode}» обов'язкова для методології «${methodology}».`,
    rowKey: 'r1',
    columnCode,
  })),
);

function mockServer(validation: unknown[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) =>
      init?.method === 'PATCH'
        ? new Response(JSON.stringify({ appliedCells: 1, rowVersions: { r1: 'v2' }, validation }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          })
        : new Response(JSON.stringify(sliceFixture()), { status: 200, headers: { 'Content-Type': 'application/json' } }),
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
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetNeedsInput();
  vi.unstubAllGlobals();
});

async function patches(n: number): Promise<void> {
  await waitFor(() => expect(vi.mocked(fetch).mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(n), {
    timeout: 8_000,
  });
}

describe('DocumentGrid: попередження обов’язкових колонок під час введення', () => {
  it('DOCUX L2: Warn — лічильник КОМІРОК у тулбарі (не банер), перелік — посилання з назвами колонок; повторне збереження не додає', async () => {
    mockServer(Legacy);
    show();
    await screen.findByTestId('revogrid-stub');
    const user = userEvent.setup();

    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));
    await patches(1);
    const counter = await waitFor(() => {
      const node = document.querySelector<HTMLElement>('[data-needs-input-count]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });

    // Collapsed: no list, no Ukrainian text, no alert banner above the grid; yellow (Warn), 2 cells.
    expect(counter.getAttribute('aria-expanded')).toBe('false');
    expect(counter.textContent).toContain('grid.needsInput.counter (count=2)');
    expect(document.querySelector('[data-needs-input-counter]')?.getAttribute('data-needs-input-counter')).toBe('warn');
    expect(screen.queryByRole('list')).toBeNull();
    expect(document.body.textContent).not.toMatch(/обов'язкова|Колонка/);
    expect(document.querySelector('.mantine-Alert-root')).toBeNull();

    // Second save of the same row — the same response: nothing accumulates.
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));
    await patches(2);

    const toggle = document.querySelector<HTMLElement>('[data-needs-input-count]') as HTMLElement;
    expect(toggle.textContent).toContain('(count=2)');
    await user.click(toggle);
    const list = await screen.findByRole('list', {}, { timeout: 5_000 });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]?.textContent).toContain('Type of equipment · ⟦permits.history.rowPosition (n=1)⟧');
    expect(items[1]?.textContent).toContain('Type of fuel · ⟦permits.history.rowPosition (n=1)⟧');
    expect(list.querySelectorAll('[data-needs-input-link]')).toHaveLength(2);
    expect(list.textContent).not.toMatch(/Land_|[Ѐ-ӿ]/);
  });
});

/** A slice with a template `isRequired` column (NAME) and an empty cell in a preset row. */
function requiredSlice(): TableSliceDto {
  const base = sliceFixture();
  return {
    ...base,
    columns: base.columns.map((column) => ({ ...column, isRequired: column.code === 'NAME', isRequiredByMethodology: false })),
    rows: [{ cells: {}, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
  };
}

describe('DocumentGrid: «Required» одразу при відкритті (DOCUX L2-1, L2-2)', () => {
  it('порожня обов’язкова комірка шаблону — лічильник «1 required cell» червоний БЕЗ збереження; набрали значення — зник', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_path: string, init?: RequestInit) =>
        init?.method === 'PATCH'
          ? new Response(JSON.stringify({ appliedCells: 1, rowVersions: { r1: 'v2' }, validation: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
          : new Response(JSON.stringify(requiredSlice()), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    );
    show();
    await screen.findByTestId('revogrid-stub');

    const counter = await waitFor(() => {
      const node = document.querySelector<HTMLElement>('[data-needs-input-count]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });
    expect(counter.textContent).toContain('grid.needsInput.counter (count=1)');
    expect(document.querySelector('[data-needs-input-counter]')?.getAttribute('data-needs-input-counter')).toBe('block');
    expect(vi.mocked(fetch).mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(0);
    // The sheet store sees the same cell (F8, "Submit" counter).
    expect(allNeedsInput().map((entry) => `${entry.cell.rowKey}:${entry.cell.columnCode}:${entry.cell.level}`)).toEqual(['r1:NAME:block']);

    // L2-2: a value was typed (not yet saved) — the mark disappeared at once.
    await userEvent.setup().click(screen.getByRole('button', { name: 'simulate-edit' }));
    await waitFor(() => expect(document.querySelector('[data-needs-input-count]')).toBeNull());
    expect(allNeedsInput()).toHaveLength(0);
  });
});

