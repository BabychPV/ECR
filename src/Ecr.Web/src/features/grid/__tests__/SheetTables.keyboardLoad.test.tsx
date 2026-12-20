import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { SheetTables } from '../SheetTables';

/**
 * T3-10: lazy tables were unreachable by keyboard - the placeholder "This table loads when you scroll to
 * it" had no focusable element, and an operator without a mouse had to scroll the page. Now the placeholder
 * has a button: Tab → Enter mounts the grid, and focus of the vanished placeholder moves to the table title.
 *
 * ⚠ `DocumentGrid` and `IntersectionObserver` are mocked (see `SheetTables.lazy.test.tsx`): what is checked is
 * the mount and focus decision, not the grid.
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId }: { tableInstanceId: number }) => (
    <div data-testid={`grid-${String(tableInstanceId)}`} />
  ),
}));

function tableFixture(index: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: `T${String(index)}`,
    tableDefId: index,
    tableInstanceId: 1000 + index,
    tableNameL10n: { values: { en: `Table ${String(index)}` } },
    tableOrdinal: index,
  } as DocumentTableDto;
}

describe('SheetTables: клавіатурний шлях до лінивої таблиці', () => {
  beforeEach(() => {
    class InertObserver {
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
      takeRecords(): IntersectionObserverEntry[] {
        return [];
      }
    }
    vi.stubGlobal('IntersectionObserver', InertObserver);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('Tab до кнопки заглушки й Enter монтують саме цю таблицю; фокус — на її заголовку', async () => {
    const user = userEvent.setup();
    render(
      <MantineProvider>
        <SheetTables
          documentId={7}
          periodKey={202609}
          periodEnd={null}
          readOnly={false}
          tables={[tableFixture(1), tableFixture(2)]}
        />
      </MantineProvider>,
    );

    expect(screen.queryByTestId('grid-1001')).toBeNull();

    // ⛔ Mutation "remove `onLoad` in the placeholder" - there is no button, Tab goes nowhere, the test is red.
    await user.tab();
    const focused = document.activeElement;
    expect(focused?.tagName).toBe('BUTTON');
    expect(focused?.textContent).toContain('grid.tableLoadNow');

    await user.keyboard('{Enter}');

    expect(await screen.findByTestId('grid-1001')).toBeTruthy();
    expect(screen.queryByTestId('grid-1002')).toBeNull();

    // Focus is not lost on BODY: it is on the title of the mounted table.
    await waitFor(() => {
      expect(document.activeElement?.hasAttribute('data-table-title')).toBe(true);
    });
    expect(document.activeElement?.textContent).toBe('Table 1');
  });
});
