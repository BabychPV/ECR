import { describe, expect, it } from 'vitest';
import type { CellStyleDto, ColumnDto, TableSliceDto } from '@/api/types';
import { gridColumns } from '../DocumentGrid';
import { cellKey } from '../permissions';
import { NoLocalFlags, type LocalCellFlags } from '../cellState';

/**
 * Directive `docs/build/directive-registry-lookup-and-cell-style.md`,
 * Part B, PR B2: "done when" — a column with style `IsBold=true` shows
 * bold text in the grid; the same cell marked as `dirty` still
 * shows the `dirty` indicator SIMULTANEOUSLY with the bold font.
 */

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Колонка 1',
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
    style: null,
    ...overrides,
  };
}

function boldStyle(): CellStyleDto {
  return {
    isBold: true,
    isItalic: false,
    foregroundArgb: null,
    backgroundArgb: null,
    horizontalAlign: null,
    verticalAlign: null,
    wrapText: false,
  };
}

function slice(overrides: Partial<TableSliceDto> = {}): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns: [column()],
    rows: [
      { rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false },
    ],
    cellPermissions: {},
    cellConfirmations: {},
    ...overrides,
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

function cellPropsOf(columns: ReturnType<typeof gridColumns>, rowKey: string) {
  const found = columns.find((c) => c.prop === 'C1');
  if (found === undefined) throw new Error('Немає колонки C1');
  if (typeof found.cellProperties !== 'function') throw new Error('cellProperties відсутній');

  return found.cellProperties({ model: { __rowKey: rowKey } } as never) ?? {};
}

describe('gridColumns — стиль колонки в живій сітці (директива registry-lookup / cell-style, PR B2)', () => {
  it('колонка без стилю — cellProperties без style взагалі', () => {
    const columns = gridColumns(slice(), false, NoLocalFlags, {}, noRequiredInput);

    expect(cellPropsOf(columns, 'R1')).not.toHaveProperty('style');
  });

  it('IsBold=true — комірка без жодного іншого стану все одно отримує font-weight: bold', () => {
    const withStyle = slice({ columns: [column({ style: boldStyle() })] });
    const columns = gridColumns(withStyle, false, NoLocalFlags, {}, noRequiredInput);
    const props = cellPropsOf(columns, 'R1');

    expect(props.style).toEqual({ fontWeight: 'bold' });

    // ⚠ The class is BASE (`ecr-cell`), not an empty string: a style by itself is not
    // counted as a "state" (`cellStateOf` would return `null` here — no
    // cell is dirty/readOnly/calculated/orphaned/rounded).
    //
    // ✒ `U-05`: next to it stands `ecr-cell-numeric` — a `Decimal` column
    // is right-aligned. It sets no background and does not compete with states.
    expect(props.class).toBe('ecr-cell ecr-cell-numeric');
  });

  it('той самий стиль І dirty-стан — ОБИДВА видимі одночасно (клас dirty + font-weight bold)', () => {
    const withStyle = slice({ columns: [column({ style: boldStyle() })] });
    const dirtyFlags: LocalCellFlags = { dirty: new Set([cellKey('R1', 'C1')]), rounded: new Set() };

    const columns = gridColumns(withStyle, false, dirtyFlags, {}, noRequiredInput);
    const props = cellPropsOf(columns, 'R1');

    // ⛔ Mutation proof of the directive: "one must not hide the other". RED would be
    // either a missing `style` (the style disappeared as soon as a state appeared) or a class
    // without `dirty` (the state disappeared as soon as a style appeared) — before fix B2 `style`
    // was not counted at all, and the first half would have been RED.
    expect(props.style).toEqual({ fontWeight: 'bold' });
    expect(props.class).toContain('dirty');
    expect(props['data-cell-state']).toBe('dirty');
  });

  /**
   * ⛔ `X-10`: the author's color and fill — via classes and variables read by
   * `cellEditors.css`; CSS applies the fill only to a cell WITHOUT `data-cell-state`.
   * Here it is proven that the cell carries both the class and the variables — and that a state does not remove them
   * (its priority is held by CSS, not by the class disappearing).
   */
  it('X-10: колір і заливка — класи ecr-cell-styled/ecr-cell-filled і змінні, поряд зі станом', () => {
    const coloured = { ...boldStyle(), foregroundArgb: (0xff1a1a1a | 0) as number, backgroundArgb: (0xffffff00 | 0) as number };
    const withStyle = slice({ columns: [column({ style: coloured })] });

    const plain = cellPropsOf(gridColumns(withStyle, false, NoLocalFlags, {}, noRequiredInput), 'R1');
    expect(plain.class).toContain('ecr-cell-styled');
    expect(plain.class).toContain('ecr-cell-filled');
    expect(plain.style).toMatchObject({ '--ecr-cell-fill': '#ffff00', '--ecr-cell-fg-light': '#1a1a1a' });
    expect(plain).not.toHaveProperty('data-cell-state');

    const dirtyFlags: LocalCellFlags = { dirty: new Set([cellKey('R1', 'C1')]), rounded: new Set() };
    const dirty = cellPropsOf(gridColumns(withStyle, false, dirtyFlags, {}, noRequiredInput), 'R1');
    expect(dirty.class).toContain('ecr-cell-filled');
    expect(dirty['data-cell-state']).toBe('dirty');
  });
});
