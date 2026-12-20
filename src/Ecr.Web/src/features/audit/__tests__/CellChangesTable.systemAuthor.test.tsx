import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { CellChangesTable, type CellChange } from '@/features/audit/CellChangesTable';
import { testTheme } from '@/test/render';

/**
 * AN-115: «person or system» in the «Who» column of the cell change journal.
 *
 * ⛔ An edit in the grid and an Excel workbook import (`Import`, `ImportOverwrite`) — the name of the person who
 * made them; recalculation, integration, migration — «System». The name of whoever launched the recalculation,
 * next to a number computed by a formula, would read as «he entered this» — so it is only in the tooltip.
 */

const Base: CellChange = {
  changedAt: '2026-09-24T10:00:00Z',
  periodKey: 202609,
  documentId: 1,
  rowKey: 'R1',
  columnDefId: 2,
  oldValue: '1',
  newValue: '2',
  changedByUserId: 3,
  origin: 'UserEdit',
  isLateEdit: false,
  rowAddedByUser: false,
  isOutOfWindow: false,
  fromArchive: false,
  isOverwrite: false,
  changedByDisplayName: 'D. Nurlanova',
  documentBusinessKey: 'AKT-001',
  documentNameL10n: null,
  columnCode: 'CO2',
  columnHeaderL10n: { values: { en: 'CO2 emissions' } },
  columnDataType: 'Decimal',
};

function authorCell(origin: string): HTMLElement {
  render(
    <MantineProvider theme={testTheme}>
      <CellChangesTable items={[{ ...Base, origin }]} />
    </MantineProvider>,
  );

  const [row] = screen.getAllByRole('row').slice(1);
  return (row as HTMLElement).querySelector('[data-audit-author]') as HTMLElement;
}

describe('CellChangesTable: автор — людина чи система (AN-115)', () => {
  // ✎ D-442: an approver's edit on a submitted sheet — also a person.
  it.each(['UserEdit', 'ApproverEdit', 'Import', 'ImportOverwrite'])('%s — ім’я того, хто змінив', (origin) => {
    const cell = authorCell(origin);

    expect(cell.textContent).toBe('D. Nurlanova');
    expect(cell.getAttribute('title')).toBe('#3');
  });

  it.each(['Recalculation', 'Integration', 'Migration'])('%s — «Система», хто запустив — у підказці', (origin) => {
    const cell = authorCell(origin);

    expect(cell.textContent).toBe('⟦audit.systemAuthor⟧');
    expect(cell.getAttribute('title')).toBe('D. Nurlanova (#3)');
  });
});
