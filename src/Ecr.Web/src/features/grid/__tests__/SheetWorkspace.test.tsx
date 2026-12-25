import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { useEffect, useState, type JSX } from 'react';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { DocumentTableDto } from '@/api/types';
import { SheetWorkspace } from '../SheetWorkspace';
import { useShownTable } from '../shownTable';

let shownKey: string | null = null;
function ShownProbe(): null {
  shownKey = useShownTable();
  return null;
}
const shownTableKey = (): string | null => shownKey;

/**
 * Sheet workspace (`UI-22`): tree + one table, selection in the address.
 *
 * ⛔ Acceptance of card item 3: switching between tables does NOT lose unsaved edits and Undo. They
 * live in the `DocumentGrid` state (`SheetTables.tsx`), so the proof is that a grid that is already mounted
 * is not unmounted and keeps its state while the person looks at another table.
 */
const lifecycle = { mounts: new Map<number, number>(), unmounts: new Map<number, number>() };

vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId }: { tableInstanceId: number }): JSX.Element => {
    // A stand-in for "unsaved edits": a counter in component state, like `pending` in the grid.
    const [edits, setEdits] = useState(0);

    useEffect(() => {
      lifecycle.mounts.set(tableInstanceId, (lifecycle.mounts.get(tableInstanceId) ?? 0) + 1);
      return () => {
        lifecycle.unmounts.set(tableInstanceId, (lifecycle.unmounts.get(tableInstanceId) ?? 0) + 1);
      };
    }, [tableInstanceId]);

    return (
      <button type="button" data-testid={`grid-${String(tableInstanceId)}`} onClick={() => setEdits((n) => n + 1)}>
        edits:{edits}
      </button>
    );
  },
}));

vi.mock('@/features/documents/api', () => ({
  useTableStatus: () => ({
    data: [
      { tableDefId: 1, sheetCode: 'S1', filledCells: 5, inputCells: 5, errorCount: 0, warningCount: 0 },
      { tableDefId: 2, sheetCode: 'S1', filledCells: 0, inputCells: 5, errorCount: 2, warningCount: 0 },
    ],
  }),
}));

function table(ordinal: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: `T${String(ordinal)}`,
    tableDefId: ordinal,
    tableInstanceId: 100 + ordinal,
    tableNameL10n: { values: { en: `Table ${String(ordinal)}` } },
    tableOrdinal: ordinal,
  };
}

// ⚠ Stable array identity - the same as `useMemo` in `DocumentPage`.
const Tables = [table(1), table(2), table(3)];

let search = '';
function LocationProbe(): null {
  search = useLocation().search;
  return null;
}

function renderWorkspace(entry = '/documents/1?periodKey=202401'): void {
  render(
    <MantineProvider>
      {/* LIVE-REFRESH: "Refresh" and the sheet change marker work through the query cache. */}
      <QueryClientProvider client={new QueryClient()}>
        <MemoryRouter initialEntries={[entry]}>
          <SheetWorkspace documentId={1} periodKey={202401} periodEnd={null} readOnly={false} tables={Tables} />
          <LocationProbe />
          <ShownProbe />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const slot = (id: number): HTMLElement | null => document.querySelector(`[data-table-slot="${String(id)}"]`);
const treeItem = (ordinal: number): HTMLElement =>
  within(screen.getByRole('tree')).getAllByRole('treeitem')[ordinal - 1]!;

// The tree is a lazy part. Loaded here, it is on the page at once in every test, whichever of them runs first.
beforeAll(async () => {
  vi.stubGlobal('IntersectionObserver', VisibleObserver);
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ items: [] })));
  renderWorkspace();
  await screen.findByRole('tree', undefined, { timeout: 20_000 });
  cleanup();
  window.localStorage.clear();
  vi.unstubAllGlobals();
}, 30_000);

// ⚠ Cleanup BEFORE the test: the unmounting of the previous test (the library's `cleanup`) arrives
// after our `afterEach`s and would otherwise land in the next test's counters.
beforeEach(() => {
  lifecycle.mounts.clear();
  lifecycle.unmounts.clear();
  vi.stubGlobal('IntersectionObserver', VisibleObserver);
  // Sheet calculation issues (useCalculationIssues): empty - table selection does not wait for request retries.
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify({ items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
});

/**
 * An observer "as in a browser" for single-table mode: the observed slot is the only visible one,
 * so it is reported on the next tick (jsdom has no layout, and the stub from
 * `src/test/setup.ts` is inert).
 */
class VisibleObserver {
  private readonly targets = new Set<Element>();

  constructor(private readonly callback: IntersectionObserverCallback) {}

  observe(target: Element): void {
    this.targets.add(target);
    setTimeout(() => {
      if (!this.targets.has(target)) return;
      this.callback(
        [{ target, isIntersecting: true } as unknown as IntersectionObserverEntry],
        this as unknown as IntersectionObserver,
      );
    }, 0);
  }

  unobserve(target: Element): void {
    this.targets.delete(target);
  }

  disconnect(): void {
    this.targets.clear();
  }

  takeRecords(): IntersectionObserverEntry[] {
    return [];
  }
}

afterEach(() => {
  window.localStorage.clear();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('SheetWorkspace', () => {
  /*
   * ✎ integ-sheet-open-table AC-2: without ?table= - not "the first in order" but the first with issues (T2: 2 validation errors);
   * the address does not change (the link stays as it was opened), the chat sees the shown table (`shownTable`). Before -
   * always T1 (empty in Dust).
   */
  it('без ?table= — перша таблиця з проблемами, на екрані лише вона; адреса не змінюється', async () => {
    renderWorkspace();

    expect(slot(102)?.getAttribute('data-table-selected')).toBe('true');
    expect(await screen.findByTestId('grid-102')).toBeTruthy();
    // Other tables have no slot at all: not a single extra slice request.
    expect(slot(101)).toBeNull();
    expect(slot(103)).toBeNull();
    expect(treeItem(2).getAttribute('aria-selected')).toBe('true');
    await waitFor(() => expect(shownTableKey()).toBe('T2'));
    expect(new URLSearchParams(search).get('table')).toBeNull();
  });

  it('без ?table= — остання переглянута таблиця цього аркуша важить більше за проблеми', async () => {
    window.localStorage.setItem('ecr.sheet.lastTable:1:S1:', 'T3');
    renderWorkspace();

    expect(await screen.findByTestId('grid-103')).toBeTruthy();
    expect(slot(102)).toBeNull();
    await waitFor(() => expect(shownTableKey()).toBe('T3'));
  });

  it('вибір у дереві запам\'ятовується як «остання таблиця аркуша»', async () => {
    renderWorkspace('/documents/1?periodKey=202401&table=T1');

    fireEvent.click(treeItem(3));
    await screen.findByTestId('grid-103');
    expect(window.localStorage.getItem('ecr.sheet.lastTable:1:S1:')).toBe('T3');
  });

  it('посилання з ?table= відновлює вибір', () => {
    renderWorkspace('/documents/1?periodKey=202401&table=T3');

    expect(slot(103)?.getAttribute('data-table-selected')).toBe('true');
    expect(slot(101)).toBeNull();
    expect(treeItem(3).getAttribute('aria-selected')).toBe('true');
  });

  it('вибір у дереві оновлює ?table= і переносить фокус на заголовок таблиці', async () => {
    renderWorkspace();

    treeItem(2).focus();
    fireEvent.keyDown(treeItem(2), { key: 'Enter' });
    await screen.findByTestId('grid-102');

    expect(new URLSearchParams(search).get('table')).toBe('T2');
    expect(slot(102)?.getAttribute('data-table-selected')).toBe('true');
    expect(document.activeElement).toBe(slot(102)?.querySelector('[data-table-title]'));
  });

  it('перехід між таблицями не розмонтовує сітку і не губить її стан (правки, Undo)', async () => {
    renderWorkspace('/documents/1?periodKey=202401&table=T1');

    // "Unsaved edit" in the first table.
    fireEvent.click(await screen.findByTestId('grid-101'));
    expect(screen.getByTestId('grid-101').textContent).toBe('edits:1');

    fireEvent.click(treeItem(2));
    await screen.findByTestId('grid-102');
    expect(slot(101)?.style.display).toBe('none');
    expect(slot(102)?.style.display).toBe('');

    fireEvent.click(treeItem(1));

    expect(lifecycle.unmounts.get(101) ?? 0).toBe(0);
    expect(lifecycle.mounts.get(101)).toBe(1);
    expect(screen.getByTestId('grid-101').textContent).toBe('edits:1');
    // The second table also stayed mounted, just hidden.
    expect(slot(102)?.style.display).toBe('none');
    expect(lifecycle.unmounts.get(102) ?? 0).toBe(0);
  });

  it('перемикач ховає дерево і пам’ятає це; aria-expanded каже стан', () => {
    renderWorkspace();

    const toggle = screen.getByTestId('table-navigator-toggle');
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(toggle.getAttribute('aria-controls')).toBe(screen.getByTestId('table-navigator').id);

    fireEvent.click(toggle);
    expect(screen.getByTestId('table-navigator').hidden).toBe(true);
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(window.localStorage.getItem('ecr.tableNavigator.hidden')).toBe('1');
  });

  it('?view=all — колишній стос усіх таблиць, без дерева', () => {
    renderWorkspace('/documents/1?periodKey=202401&view=all');

    expect(screen.queryByTestId('table-navigator')).toBeNull();
    expect(document.querySelectorAll('[data-table-slot]')).toHaveLength(3);
  });
});
