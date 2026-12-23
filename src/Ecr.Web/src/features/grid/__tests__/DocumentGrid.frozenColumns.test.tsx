import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetFocus } from '../focusStore';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';
import type { CellNavigationRequest } from '../cellNavigation';
import { frozenColumnsCacheKey } from '@/features/preferences/frozenColumnsSync';
import { MeQueryKey } from '@/shared/session/useSession';

/** Current user (owner of the `localStorage` cache, P3 05.11). */
const Me = 11;

/**
 * Pinned key columns (`frozenColumns.ts`): the grid gets `pin: 'colPinStart'`, and RevoGrid events from the
 * pinned and scrollable viewports are converted into GLOBAL column indices for paste/copy.
 *
 * ⚠ RevoGrid is replaced (as in all `DocumentGrid.*.test.tsx`): the stub returns the columns passed to it and
 * accepts real `CustomEvent('focuscell'|'setrange')` with `bubbles/composed`, like `revogr-overlay-selection`.
 */
let stub: HTMLElement | null = null;
let lastColumns: ColumnRegular[] = [];
const revo = {
  componentOnReady: vi.fn(() => Promise.resolve()),
  scrollToCoordinate: vi.fn(() => Promise.resolve()),
  setCellsFocus: vi.fn(() => Promise.resolve()),
};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { columns?: ColumnRegular[] }) => {
    lastColumns = props.columns ?? [];

    return (
      <div
        data-testid="revogrid-stub"
        ref={(node) => {
          if (node === null) return;
          stub = node;
          // For "go to cell": the real `revo-grid` methods that `revealGridCell` calls.
          if (node.querySelector('revo-grid') === null) node.append(Object.assign(document.createElement('revo-grid'), revo));
        }}
      />
    );
  },
}));

function column(code: string, ordinal: number, dataType: string): ColumnDto {
  return {
    code,
    dataType,
    defaultValue: null,
    displayFormat: null,
    header: `H-${code}`,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  } as unknown as ColumnDto;
}

/** Row label + two non-numeric columns + a numeric one + a non-numeric one: by default the label, C1, C2 are pinned. */
function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1', 0, 'Text'), column('C2', 1, 'Text'), column('C3', 2, 'Decimal'), column('C4', 3, 'Text')],
    rows: ['r1', 'r2', 'r3'].map((rowKey, index) => ({
      cells: { C1: `${rowKey}-1`, C2: `${rowKey}-2`, C3: '5', C4: `${rowKey}-4` },
      isOrphaned: false,
      label: `Рядок ${rowKey}`,
      ordinal: index,
      rowKey,
      rowVersion: `v${index}`,
      rowKind: 'Item' as const,
    })),
  } as unknown as TableSliceDto;
}

const patched: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] = [];
const preferenceWrites: { method: string; path: string; body: unknown }[] = [];

/** Saved user choice (key grid.frozenColumns.1); without it a table (5 columns) is narrow and by default is not pinned. */
function mockServer(frozen?: number): void {
  patched.length = 0;
  preferenceWrites.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const body = JSON.parse(String(init.body)) as { rows: typeof patched };
        patched.push(...body.rows);

        return new Response(JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // ⚠ The grid reads the profile (`useLookupTargetsSource` → `useSession`, staleTime 0): without a `/me` response the stub
      // would return the table slice, `userId` in the query cache would vanish, and the `localStorage` cache (keyed per user) would not be written.
      if (/\/api\/v1\/me(\?|$)/.test(String(path))) {
        return new Response(JSON.stringify({ userId: Me, permissions: ['Registry.View'] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (String(path).includes('/api/v1/registries')) {
        return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      if (String(path).includes('/me/preferences')) {
        if (init?.method === 'PUT' || init?.method === 'DELETE') {
          preferenceWrites.push({ method: init.method, path: String(path), body: init.body === undefined ? null : JSON.parse(String(init.body)) });
        }

        const isRead = init?.method === 'GET' || init?.method === undefined;
        const saved = frozen === undefined ? [] : [{ key: 'grid.frozenColumns.1', value: frozen, updatedAt: '2026-11-05T00:00:00Z' }];

        return new Response(isRead ? JSON.stringify(saved) : null, {
          status: init?.method === 'DELETE' ? 204 : 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(sliceFixture()), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

/** ✎ AC-5 item 3: column pinning / "Reset width" / "manual only" — in the "View ▾" menu: open it first. */
async function openViewMenu(): Promise<void> {
  fireEvent.click((await screen.findByText('⟦grid.toolbar.view⟧')).closest('button') as HTMLElement);
}

function show(navigateTo?: CellNavigationRequest): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(MeQueryKey, { userId: Me });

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
          {...(navigateTo === undefined ? {} : { navigateTo })}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** `focuscell` from the given viewport: `x` is from the start of the VIEWPORT, like in the real RevoGrid. */
function focus(colType: 'colPinStart' | 'rgCol', x: number, y: number): void {
  stub?.dispatchEvent(
    new CustomEvent('focuscell', {
      bubbles: true,
      composed: true,
      detail: { rowType: 'rgRow', colType, focus: { x, y }, end: { x, y } },
    }),
  );
}

/** `setrange` from the given viewport (the event path contains `revogr-viewport-scroll.<colType>`). */
function range(colType: 'colPinStart' | 'rgCol', x: number, y: number, x1: number, y1: number): void {
  const viewport = document.createElement('revogr-viewport-scroll');
  viewport.classList.add(colType);
  stub?.append(viewport);
  viewport.dispatchEvent(
    new CustomEvent('setrange', { bubbles: true, composed: true, detail: { type: 'rgRow', x, y, x1, y1 } }),
  );
  viewport.remove();
}

function clipboard(text: string): { clipboardData: { getData: () => string; setData: ReturnType<typeof vi.fn> } } {
  return { clipboardData: { getData: () => text, setData: vi.fn() } };
}

function pinnedProps(): (string | undefined)[] {
  return lastColumns.map((c) => c.pin);
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetFocus();
  stub = null;
  lastColumns = [];
  localStorage.clear();
  revo.componentOnReady.mockClear();
  revo.scrollToCoordinate.mockClear();
  revo.setCellsFocus.mockClear();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: закріплені колонки', () => {
  it('вузька таблиця: типово нічого не закріплено; явний вибір «до колонки C2» закріплює підпис, C1, C2', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    await waitFor(() => expect(lastColumns).toHaveLength(5));
    expect(pinnedProps()).toEqual([undefined, undefined, undefined, undefined, undefined]);
    expect(lastColumns.map((c) => c.prop)).toEqual(['__rowLabel', 'C1', 'C2', 'C3', 'C4']);

    await openViewMenu();
    const select = await screen.findByRole('combobox', { name: /grid\.frozenColumns\.label/ });
    fireEvent.change(select, { target: { value: '3' } });

    await waitFor(() => expect(pinnedProps()).toEqual(['colPinStart', 'colPinStart', 'colPinStart', undefined, undefined]));
  });

  it('вставка з закріпленої колонки лягає у правильні колонки через межу в\'юпортів', async () => {
    mockServer(3);
    show();
    const grid = await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(lastColumns).toHaveLength(5));
    await waitFor(() => expect(pinnedProps()[2]).toBe('colPinStart'));

    // Pinned viewport: x=2 is C2 (0 - label, 1 - C1).
    focus('colPinStart', 2, 1);
    fireEvent.paste(grid, clipboard('ab\t7\n'));

    await waitFor(() => expect(patched).toHaveLength(1));
    expect(patched[0]?.rowKey).toBe('r2');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2', 'C3']);
  });

  it('фокус у прокручуваному в\'юпорті зсувається на кількість закріплених: rgCol x=0 - це C3', async () => {
    mockServer(3);
    show();
    const grid = await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(lastColumns).toHaveLength(5));
    await waitFor(() => expect(pinnedProps()[2]).toBe('colPinStart'));

    focus('rgCol', 0, 0);
    fireEvent.paste(grid, clipboard('9\tz\n'));

    await waitFor(() => expect(patched).toHaveLength(1));
    expect(patched[0]?.rowKey).toBe('r1');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C3', 'C4']);
  });

  it('копіювання діапазону всередині кожного боку віддає свої колонки', async () => {
    mockServer(3);
    show();
    const grid = await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(lastColumns).toHaveLength(5));
    await waitFor(() => expect(pinnedProps()[2]).toBe('colPinStart'));

    range('colPinStart', 1, 0, 2, 1);
    const pinnedCopy = clipboard('');
    fireEvent.copy(grid, pinnedCopy);
    expect(pinnedCopy.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r1-1\tr1-2\nr2-1\tr2-2\n');

    range('rgCol', 1, 0, 1, 1);
    const scrolledCopy = clipboard('');
    fireEvent.copy(grid, scrolledCopy);
    expect(scrolledCopy.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r1-4\nr2-4\n');
  });

  it('вибір «None» знімає закріплення, пишеться в кеш і на сервер; події рахуються без зсуву', async () => {
    mockServer(3);
    show();
    const grid = await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(lastColumns).toHaveLength(5));
    await waitFor(() => expect(pinnedProps()[2]).toBe('colPinStart'));

    await openViewMenu();
    const select = await screen.findByRole('combobox', { name: /grid\.frozenColumns\.label/ });
    fireEvent.change(select, { target: { value: '0' } });

    await waitFor(() => expect(pinnedProps()).toEqual([undefined, undefined, undefined, undefined, undefined]));
    expect(localStorage.getItem(frozenColumnsCacheKey(Me, 1))).toBe('0');
    await waitFor(() => expect(preferenceWrites).toHaveLength(1));
    expect(preferenceWrites[0]).toMatchObject({ method: 'PUT', body: 0 });
    expect(preferenceWrites[0]?.path).toContain('grid.frozenColumns.1');

    // Without pinned columns rgCol x=1 is global column 1 = C1.
    focus('rgCol', 1, 0);
    fireEvent.paste(grid, clipboard('p\tq\n'));

    await waitFor(() => expect(patched).toHaveLength(1));
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C1', 'C2']);
  });

  it('вибір «до колонки C3» закріплює чотири перші колонки; «Default» повертає типове й видаляє ключ', async () => {
    mockServer(3);
    show();
    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(lastColumns).toHaveLength(5));
    await waitFor(() => expect(pinnedProps()[2]).toBe('colPinStart'));

    await openViewMenu();
    const select = await screen.findByRole('combobox', { name: /grid\.frozenColumns\.label/ });
    fireEvent.change(select, { target: { value: '4' } });
    await waitFor(() => expect(pinnedProps()).toEqual(['colPinStart', 'colPinStart', 'colPinStart', 'colPinStart', undefined]));

    fireEvent.change(select, { target: { value: 'default' } });
    await waitFor(() => expect(pinnedProps()).toEqual([undefined, undefined, undefined, undefined, undefined]));
    expect(localStorage.getItem(frozenColumnsCacheKey(Me, 1))).toBeNull();
    await waitFor(() => expect(preferenceWrites.map((w) => w.method)).toEqual(['PUT', 'DELETE']));
  });

  it('перехід до комірки: прокручувана ціль іде в rgCol зі зсувом, закріплена - в colPinStart', async () => {
    mockServer(3);
    show({ tableDefId: 1, rowKey: 'r2', columnCode: 'C3', seq: 1 });

    // C3 is global column 3; 3 are pinned (label, C1, C2), so it is the first rgCol column: x=0.
    await waitFor(() => expect(revo.setCellsFocus).toHaveBeenCalledWith({ x: 0, y: 1 }, { x: 0, y: 1 }));
    expect(revo.scrollToCoordinate).toHaveBeenCalledWith({ x: 0, y: 1 });
  });

  it('перехід до закріпленої колонки: фокус у colPinStart зі своїм x, без прокрутки по x', async () => {
    mockServer(3);
    show({ tableDefId: 1, rowKey: 'r1', columnCode: 'C2', seq: 1 });

    // C2 is global column 2, in the pinned viewport x=2.
    await waitFor(() => expect(revo.setCellsFocus).toHaveBeenCalledWith({ x: 2, y: 0 }, { x: 2, y: 0 }, 'colPinStart'));
    expect(revo.scrollToCoordinate).toHaveBeenCalledWith({ y: 0 });
  });
  it('випадний список має підпис і пункти: Default, None, «до колонки» для перших колонок', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    await openViewMenu();
    const select = await screen.findByRole('combobox', { name: /grid\.frozenColumns\.label/ });
    const options = Array.from(select.querySelectorAll('option')).map((o) => o.value);

    // 5 grid columns: default, 0, 1..4 (the last column is not offered)
    expect(options).toEqual(['default', '0', '1', '2', '3', '4']);
    expect((select as HTMLSelectElement).value).toBe('default');
  });
});
