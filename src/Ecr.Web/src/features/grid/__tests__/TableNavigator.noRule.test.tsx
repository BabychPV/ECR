import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { TableNavigator } from '../TableNavigator';
import { buildTableTree } from '../tableTreeModel';

/**
 * The "rows without a methodology rule" mark in the table tree (AN-69): a number on the table row, in the tree row name
 * - text with a counter; a table without problems - without a mark.
 *
 * Mutation proof (done, restored): the condition `noRule > 0` -> `true` draws "0" and fails "zero - no mark";
 * removing `noRuleText` from `aria-label` fails "accessible name"; looking for the counter not by `tableCode` fails "number".
 */
function table(ordinal: number, name: string): DocumentTableDto {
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
    tableNameL10n: { values: { en: name } },
    tableOrdinal: ordinal,
  };
}

const items = buildTableTree([table(1, 'Mass emissions'), table(2, 'Fuel use'), table(3, 'Hours')], undefined);

afterEach(cleanup);

function renderTree(counts: ReadonlyMap<string, number>) {
  render(
    <MantineProvider>
      <TableNavigator id="nav" items={items} selectedTableInstanceId={101} onSelect={() => undefined} issueCounts={counts} />
    </MantineProvider>,
  );
}

const rows = (): HTMLElement[] => within(screen.getByRole('tree')).getAllByRole('treeitem');

describe('TableNavigator - рядки без правила', () => {
  it('число на рядку таблиці з проблемами', () => {
    renderTree(new Map([['T2', 3]]));

    const badges = screen.getAllByTestId('table-no-rule-badge');
    expect(badges).toHaveLength(1);
    expect(badges[0]!.textContent).toBe('3');
    expect(within(rows()[1]!).getByTestId('table-no-rule-badge')).toBe(badges[0]);
  });

  it('доступна назва рядка дерева несе лічильник', () => {
    renderTree(new Map([['T2', 3]]));

    expect(rows()[1]!.getAttribute('aria-label')).toContain('⟦calculationIssues.badgeLabel (count=3)⟧');
    expect(rows()[0]!.getAttribute('aria-label')).not.toContain('calculationIssues');
  });

  it('фільтр ⚠: аркуш із 15 таблиць, 4 з проблемами розрахунку, помилок перевірки 0 - рівно ці 4', () => {
    const many = buildTableTree(Array.from({ length: 15 }, (_v, i) => table(i + 1, `Table ${String(i + 1)}`)), undefined);
    const counts = new Map([['T5', 1], ['T8', 2], ['T10', 1], ['T15', 3]]);
    render(
      <MantineProvider>
        <TableNavigator id="nav" items={many} selectedTableInstanceId={101} onSelect={() => undefined} issueCounts={counts} />
      </MantineProvider>,
    );

    fireEvent.click(screen.getByRole('button', { name: /grid\.tree\.errorsOnly/ }));

    expect(rows()).toHaveLength(4);
    expect(screen.queryByText(/grid\.tree\.nothingFound/)).toBeNull();
  });

  it('нуль або порожня мапа - без позначки', () => {
    renderTree(new Map([['T1', 0]]));

    expect(screen.queryByTestId('table-no-rule-badge')).toBeNull();
  });
});
