import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { CellChangesTable, rowText, type CellChange } from '@/features/audit/CellChangesTable';
import { testTheme } from '@/test/render';

/**
 * audit-filters-followup AC-12: in «Document · cell» the raw GUID row key (a row added by a person) is not shown as
 * 32 characters. The source of the human label is `rowLabelL10n` (`cfg.RowDef.LabelL10n` of a fixed row); a dynamic
 * row has no label anywhere, so «Row» + the start of the key, the full key in the tooltip.
 */
const Guid = 'f9f64b6282654c8083b2dd81252770be';

function change(rowKey: string, label?: string): CellChange {
  return {
    changedAt: '2026-11-20T10:00:00Z',
    periodKey: 202611,
    documentId: 96,
    rowKey,
    ...(label === undefined ? {} : { rowLabelL10n: { values: { en: label } } }),
    columnDefId: 1,
    columnCode: 'M10',
    oldValue: '1',
    newValue: '2',
    changedByUserId: 5,
    origin: 'UserEdit',
    isLateEdit: false,
    rowAddedByUser: false,
    isOutOfWindow: false,
    isOverwrite: false,
    fromArchive: false,
  } as CellChange;
}

afterEach(cleanup);

describe('rowText', () => {
  it('мітка рядка шаблону > короткий код як є > GUID скорочено', () => {
    expect(rowText(change('r1', 'Boiler 1'))).toBe('Boiler 1');
    expect(rowText(change('LTD-A02'))).toBe('LTD-A02');
    expect(rowText(change(Guid))).toBe('⟦grid.rowLabelHeader⟧ f9f64b62…');
  });

  it('AC-13: рядок, доданий людиною, з номером на екрані — «Row N»; мітка шаблону важливіша за номер', () => {
    // Mutation (local): remove the `rowOrdinal` branch in `rowText` — red (again «Row f9f64b62…»).
    expect(rowText({ ...change(Guid), rowOrdinal: 7 })).toBe('⟦grid.rowLabelHeader⟧ 7');
    expect(rowText({ ...change(Guid, 'Boiler 1'), rowOrdinal: 7 })).toBe('Boiler 1');
    // ✎ DOCUX (UI review 27.11, coordinator): a row without a label — «Row N» for ANY key, like the formula row and the inspector
    // (a generated key «p1-T3_00-0020» is not a human-facing code). Until then a readable key stayed a key (AC-13).
    expect(rowText({ ...change('LTD-A02'), rowOrdinal: 3 })).toBe('⟦grid.rowLabelHeader⟧ 3');
    expect(rowText({ ...change('p1-T3_00-0020'), rowOrdinal: 20 })).toBe('⟦grid.rowLabelHeader⟧ 20');
    // ⛔ b19: «Row 0» is never shown (0 is not an on-screen position).
    expect(rowText({ ...change('p1-T3_00-0020'), rowOrdinal: 0 })).toBe('p1-T3_00-0020');
    expect(rowText({ ...change(Guid), rowOrdinal: 0 })).toBe('⟦grid.rowLabelHeader⟧ f9f64b62…');
    expect(rowText({ ...change(Guid), rowOrdinal: null })).toBe('⟦grid.rowLabelHeader⟧ f9f64b62…');
  });

  it('борги 27.11 (п. 5): рядка вже немає, а сервер каже «додала людина» — «Row (added by a user)», не ключ', () => {
    // Mutation (local): remove the `rowAddedByUser` branch in `rowText` — red (again the key / «Row f9f64b62…»).
    expect(rowText({ ...change('p1-T3_00-0020'), rowAddedByUser: true })).toBe('⟦grid.rowLabelHeader⟧ ⟦row.addedByUser⟧');
    expect(rowText({ ...change(Guid), rowAddedByUser: true })).toBe('⟦grid.rowLabelHeader⟧ ⟦row.addedByUser⟧');
    // The on-screen number and the template label matter more; a template row (no marker) — its own code.
    expect(rowText({ ...change('p1-T3_00-0020'), rowOrdinal: 20, rowAddedByUser: true })).toBe('⟦grid.rowLabelHeader⟧ 20');
    expect(rowText({ ...change('LTD-A02'), rowAddedByUser: false })).toBe('LTD-A02');
  });
});

describe('CellChangesTable: рядок комірки', () => {
  it('GUID не показується повністю, повний ключ — у підказці', () => {
    render(
      <MantineProvider theme={testTheme}>
        <CellChangesTable items={[change(Guid), change('LTD-A02')]} />
      </MantineProvider>,
    );
    expect(screen.queryByText(new RegExp(Guid, 'u'))).toBeNull();
    expect(screen.getByText(/f9f64b62…/u)).toBeTruthy();
    expect(screen.getByText(/LTD-A02 · /u)).toBeTruthy();
    expect(document.querySelector(`[title*="${Guid}"]`)).not.toBeNull();
  });
});
