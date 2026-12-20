import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { JSX } from 'react';
import type { DocumentTableDto } from '@/api/types';
import { SheetTables } from '../SheetTables';

/**
 * C1-01: in "single table" mode the visited tables stay mounted as hidden grids; this is
 * deliberate (edits, Undo). But:
 *   1. a hidden grid must know it is hidden (`hidden`), otherwise every recalculation
 *      re-requests its slice (`invalidateSlices`);
 *   2. after switching to another sheet/period and back, ALL once-visited grids must NOT be mounted
 *      in one commit: they were already unmounted, and the ids stayed in `mounted`.
 *
 * ⚠ `DocumentGrid` is replaced, `IntersectionObserver` removed: then `SheetTables` mounts only
 * the selected table (deliberate degradation without an observer), and the decision is visible without layout.
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId, hidden }: { tableInstanceId: number; hidden?: boolean }): JSX.Element => (
    <div data-testid={`grid-${String(tableInstanceId)}`} data-hidden={hidden === true ? 'true' : 'false'} />
  ),
}));

function table(index: number, sheetDefId: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: `S${String(sheetDefId)}`,
    sheetDefId,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: sheetDefId,
    tableCode: `T${String(index)}`,
    tableDefId: index,
    tableInstanceId: 1000 + index,
    tableNameL10n: { values: { en: `Table ${String(index)}` } },
    tableOrdinal: index,
  } as DocumentTableDto;
}

// ⚠ Stable identity of arrays, like `useMemo` in `DocumentPage`.
const SheetA = [table(1, 1), table(2, 1), table(3, 1)];
const SheetB = [table(4, 2)];

function ui(tables: DocumentTableDto[], selected: number): JSX.Element {
  return (
    <MantineProvider>
      <SheetTables
        documentId={7}
        periodKey={202609}
        readOnly={false}
        tables={tables}
        layout="single"
        selectedTableInstanceId={selected}
        onSelectTable={() => undefined}
      />
    </MantineProvider>
  );
}

const mountedSlots = (): number => document.querySelectorAll('[data-table-mounted="true"]').length;

describe('C1-01 · SheetTables «одна таблиця»', () => {
  beforeEach(() => {
    vi.stubGlobal('IntersectionObserver', undefined);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('невибрана змонтована сітка отримує hidden, вибрана — ні', () => {
    const view = render(ui(SheetA, 1001));
    view.rerender(ui(SheetA, 1002));

    expect(view.getByTestId('grid-1001').getAttribute('data-hidden')).toBe('true');
    expect(view.getByTestId('grid-1002').getAttribute('data-hidden')).toBe('false');
  });

  it('повернення на аркуш монтує лише вибрану таблицю, а не всі колись відвідані', () => {
    const view = render(ui(SheetA, 1001));
    view.rerender(ui(SheetA, 1002));
    view.rerender(ui(SheetA, 1003));
    expect(mountedSlots()).toBe(3);

    view.rerender(ui(SheetB, 1004));
    expect(mountedSlots()).toBe(1);

    view.rerender(ui(SheetA, 1001));

    // ⛔ The core: before the fix this was 3, ids 1002 and 1003 stayed in `mounted`.
    expect(mountedSlots()).toBe(1);
    expect(view.queryByTestId('grid-1002')).toBeNull();
    expect(view.queryByTestId('grid-1003')).toBeNull();
  });
});
