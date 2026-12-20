import { describe, it, expect } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { captureEdit, coerce } from '@/features/grid/edits';
import { cellKey } from '@/features/grid/permissions';

/**
 * Capturing an edit from the grid.
 *
 * ⚠ This is where the defect found by the Stage 6 audit lived: the edit handler was not
 * connected at all, and the grid showed the entered value **without
 * saving it**. The table looked filled in until it was reopened —
 * and with no sign of failure.
 */
function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Обсяг',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function slice(
  columns: ColumnDto[] = [column()],
  permissions: Record<string, string> = {},
): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202603,
    columns,
    rows: [
      {
        rowKey: 'R1',
        ordinal: 1,
        rowKind: 'Static',
        label: null,
        rowVersion: '0x2A',
        cells: { C1: 10 },
        isOrphaned: false,
      },
    ],
    cellPermissions: permissions,
    cellConfirmations: {},
  };
}

describe('Правка в grid', () => {
  it('ФВ-3.6: введене значення потрапляє в збереження разом із версією рядка', () => {
    const captured = captureEdit(slice(), { columnCode: 'C1', rowKey: 'R1', raw: '12,5' });

    expect(captured).not.toBeNull();

    // ✎ 2026-09-21: it used to be `toBe(12.5)`. After `e470777a` `decimal` goes to
    // the server as a STRING — `Number` on this path lost the 16th digit
    // (`String(Number('1234.1234567890123456'))` gives `'1234.1234567890124'`).
    // The input comma is normalized, as before.
    expect(captured?.pending.value).toBe('12.5');

    // ⚠ Without baseVersion the next patch would get a 409 on its own changes —
    // a conflict with itself that cannot be explained to the user.
    expect(captured?.pending.baseVersion).toBe('0x2A');
  });

  it('крок історії пам’ятає попереднє значення', () => {
    const captured = captureEdit(slice(), { columnCode: 'C1', rowKey: 'R1', raw: '99' });

    // ⚠ `before` stays a number: that is what lay in the fixture slice. `after`
    // is a string, because the new value goes to the server as a string (`e470777a`).
    expect(captured?.step).toEqual({ rowKey: 'R1', columnCode: 'C1', before: 10, after: '99' });
  });

  it('правка забороненої комірки не захоплюється', () => {
    // ⛔ The permission is checked once more: fill-handle and programmatic edits bypass
    // the editor, which does not open a forbidden cell.
    const data = slice([column()], { [cellKey('R1', 'C1')]: 'PeriodClosed' });

    expect(captureEdit(data, { columnCode: 'C1', rowKey: 'R1', raw: '1' })).toBeNull();
  });

  it('правка обчисленої комірки не захоплюється', () => {
    const data = slice([column({ dataType: 'Formula' })]);

    expect(captureEdit(data, { columnCode: 'C1', rowKey: 'R1', raw: '1' })).toBeNull();
  });

  it('невідомі колонка чи рядок дають відмову, а не порожню правку', () => {
    expect(captureEdit(slice(), { columnCode: 'НЕМА', rowKey: 'R1', raw: '1' })).toBeNull();
    expect(captureEdit(slice(), { columnCode: 'C1', rowKey: 'НЕМА', raw: '1' })).toBeNull();
    expect(captureEdit(slice(), { columnCode: '', rowKey: '', raw: '1' })).toBeNull();
  });

  it('нерозпізнане число лишається текстом, а не стає нулем', () => {
    // A zero in a report reads as a measurement; the server will reply
    // ECR-CELL-0422 with the column name, and that is more honest.
    expect(coerce('н/д', 'Decimal')).toBe('н/д');
    expect(coerce('', 'Decimal')).toBeNull();
  });

  it('правка, що не змінює значення, правкою не є', () => {
    // ⛔ `e470777a`: the server returns the value at the column scale, the operator sees
    // `10` and types `10`, and RevoGrid reports `afteredit` on every exit from the
    // editor. A text comparison would call this an edit, and the cell would get
    // an unsaved mark out of thin air.
    expect(captureEdit(slice(), { columnCode: 'C1', rowKey: 'R1', raw: '10' })).toBeNull();
    expect(captureEdit(slice(), { columnCode: 'C1', rowKey: 'R1', raw: '10.0000000000' })).toBeNull();
  });

  it('порожнє булеве не стає «ні»', () => {
    // "Not filled in" and "no" are different states, and reducing the former to the latter
    // means inventing an answer on the user's behalf.
    expect(coerce('', 'Bool')).toBeNull();
    expect(coerce('так', 'Bool')).toBe(true);
    expect(coerce('false', 'Bool')).toBe(false);
  });

  // ⛔ registry-lookup directive, PR A4: `LookupCellEditor` always sends here
  // the string form of `entry.Id` (`String(entryId)`) or an empty string
  // (selection cleared) — NEVER the display text (`entry.Display`). Before this branch
  // `coerce()` had no separate case for `'Lookup'` and fell through to
  // `return raw`, i.e. it would store the DECIMAL NUMBER as a STRING — and
  // `CellValueReader.Read` (backend) would parse the `'3'` string into
  // `ValueRegistryEntryId` correctly only by accident, via the `int.TryParse`
  // fallback, and the result would still NOT be a number on the client (violating the
  // `PatchCellsRequest.PatchCell.Value: object` contract, where Lookup cells must
  // carry a number — `directive-registry-lookup-and-cell-style.md`, PR A4,
  // "saving — ValueRegistryEntryId (a number), not text").
  it('Lookup: рядкове представлення entryId стає числом', () => {
    expect(coerce('3', 'Lookup')).toBe(3);
    expect(coerce('42', 'Lookup')).toBe(42);
  });

  it('Lookup: порожній вибір (скасування) — null, не 0 і не порожній рядок', () => {
    expect(coerce('', 'Lookup')).toBeNull();
    expect(coerce('   ', 'Lookup')).toBeNull();
  });

  it('Lookup: нерозпізнаний ідентифікатор лишається текстом (сервер відповість ECR-CELL-0422)', () => {
    expect(coerce('н/д', 'Lookup')).toBe('н/д');
  });
});
