import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { CellChangesTable, showsOverwriteMark, type CellChange } from '@/features/audit/CellChangesTable';
import { testTheme } from '@/test/render';

/**
 * ✎ D-447: «overwrote someone else's edit» — a separate journal flag (`isOverwrite`). The marker stands next to
 * the origin when it is different (approver's edit); an ordinary overwrite is already read from `ImportOverwrite`,
 * so there is no second identical marker in the row.
 */

const Base: CellChange = {
  changedAt: '2026-10-24T10:00:00Z',
  periodKey: 202610,
  documentId: 1,
  rowKey: 'R1',
  columnDefId: 2,
  oldValue: '1',
  newValue: '2',
  changedByUserId: 3,
  origin: 'ApproverEdit',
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

function rows(items: CellChange[]): HTMLElement[] {
  render(
    <MantineProvider theme={testTheme}>
      <CellChangesTable items={items} />
    </MantineProvider>,
  );

  return screen.getAllByRole('row').slice(1) as HTMLElement[];
}

describe('CellChangesTable: позначка «перезаписав чужу правку» (D-447)', () => {
  it('правка погоджувача, що перезаписала чужу, має обидві позначки; без перезапису — лише походження', () => {
    const [overwritten, plain] = rows([
      { ...Base, rowKey: 'A', isOverwrite: true },
      { ...Base, rowKey: 'B', isOverwrite: false },
    ]);

    // Mutation «remove OriginCell / the isOverwrite branch» leaves the first row without a marker.
    const mark = (overwritten as HTMLElement).querySelector('[data-audit-overwrite]') as HTMLElement;
    expect(mark).not.toBeNull();
    expect(mark.textContent).toBe('⟦audit.overwriteMark⟧');
    expect(mark.getAttribute('title')).toBe('⟦audit.overwriteHint⟧');
    expect((overwritten as HTMLElement).querySelector('[data-audit-origin="ApproverEdit"]')).not.toBeNull();

    expect((plain as HTMLElement).querySelector('[data-audit-overwrite]')).toBeNull();
  });

  it('звичайний перезапис (ImportOverwrite) не дублює позначку', () => {
    const [row] = rows([{ ...Base, origin: 'ImportOverwrite', isOverwrite: true }]);

    // Mutation «remove the condition origin !== ImportOverwrite» gives a second marker here.
    expect((row as HTMLElement).querySelector('[data-audit-overwrite]')).toBeNull();
    expect((row as HTMLElement).querySelector('[data-audit-origin="ImportOverwrite"]')).not.toBeNull();
  });

  it('showsOverwriteMark: лише прапорець і походження, відмінне від ImportOverwrite', () => {
    expect(showsOverwriteMark({ isOverwrite: true, origin: 'ApproverEdit' })).toBe(true);
    expect(showsOverwriteMark({ isOverwrite: true, origin: 'ImportOverwrite' })).toBe(false);
    expect(showsOverwriteMark({ isOverwrite: false, origin: 'ApproverEdit' })).toBe(false);
  });
});
