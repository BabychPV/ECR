import { describe, expect, it, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';

/**
 * Visual indicator of a column being required ON THE GRID, BEFORE a save attempt
 * (directive "asterisk in the header"). Before this `ColumnDef.IsRequired` reached
 * the frontend (`ColumnDto.isRequired`) and was not used anywhere in rendering
 * — the operator learned about a required column only AFTER a rejected
 * `PATCH /cells`.
 *
 * ⚠ Two independent axes — plain structural requiredness (`isRequired`) and
 * a required input of the current methodology (`isRequiredByMethodology`,
 * `GetTableSliceHandler.RequiredByMethodologyColumnIdsAsync`) — are marked
 * IDENTICALLY: from the operator's view the source of the requirement does not matter
 * (`02-contracts.md`, `ColumnDto.IsRequiredByMethodology`).
 *
 * ⚠ `gridColumns` is a pure function that builds the column descriptions for RevoGrid, so it is
 * available for a unit test without mounting the web component (the same
 * approach as `gridColumns.saveError.test.ts`).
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
    ...overrides,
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

function nameOf(columns: ReturnType<typeof gridColumns>, columnCode: string): string {
  const found = columns.find((c) => c.prop === columnCode);
  if (found === undefined) {
    throw new Error(`Немає колонки ${columnCode}`);
  }

  return String(found.name);
}

describe('gridColumns — індикатор обов\'язковості колонки в заголовку', () => {
  it('звичайна колонка — заголовок без зірочки', () => {
    const columns = gridColumns(slice(), false, NoLocalFlags, {}, noRequiredInput);

    expect(nameOf(columns, 'C1')).toBe('Колонка 1');
  });

  it('ColumnDef.IsRequired — зірочка в заголовку', () => {
    const withRequired = slice({ columns: [column({ isRequired: true })] });
    const columns = gridColumns(withRequired, false, NoLocalFlags, {}, noRequiredInput);

    expect(nameOf(columns, 'C1')).toBe('Колонка 1 *');
  });

  it('обов\'язковий вхід чинної методології (IsRequiredByMethodology) — та сама зірочка', () => {
    const withMethodology = slice({ columns: [column({ isRequiredByMethodology: true })] });
    const columns = gridColumns(withMethodology, false, NoLocalFlags, {}, noRequiredInput);

    expect(nameOf(columns, 'C1')).toBe('Колонка 1 *');
  });

  it('обидві вісі одночасно — зірочка рівно одна, не дублюється', () => {
    const both = slice({ columns: [column({ isRequired: true, isRequiredByMethodology: true })] });
    const columns = gridColumns(both, false, NoLocalFlags, {}, noRequiredInput);

    expect(nameOf(columns, 'C1')).toBe('Колонка 1 *');
  });

  it('зірочка додається ПІСЛЯ одиниці виміру, а не замінює її', () => {
    const withUnit = slice({ columns: [column({ isRequired: true, unitSymbol: 'кг' })] });
    const columns = gridColumns(withUnit, false, NoLocalFlags, {}, noRequiredInput);

    expect(nameOf(columns, 'C1')).toBe('Колонка 1, кг *');
  });

  it('заголовок обов\'язкової колонки несе текстове пояснення (columnProperties.title) для читалки екрана', () => {
    const withRequired = slice({ columns: [column({ isRequired: true })] });
    const columns = gridColumns(withRequired, false, NoLocalFlags, {}, noRequiredInput);
    const found = columns.find((c) => c.prop === 'C1');

    expect(found?.columnProperties).toBeTypeOf('function');
    const props = (found?.columnProperties as (p: never) => Record<string, unknown>)(undefined as never);

    // ⚠ The catalog is not loaded in this test (the same case as
    // `decide()` in `permissions.test.ts`): `t()` returns the marked
    // key, not a translation. The test proves that an EXPLANATION exists at all (not an
    // empty string or `undefined`) — the catalog key itself
    // (`grid.columnRequiredHint`, `09-seed.sql`) carries the human text.
    expect(String(props['title'])).toContain('columnRequiredHint');
  });

  it('колонка без вимоги підказки в заголовку не отримує', () => {
    /*
     * ✒ `U-05`: the assertion is narrowed from "there is no `columnProperties` at all" to
     * "there is no hint": a numeric column now legitimately has
     * `columnProperties` with an alignment class. The point of the check is the same:
     * the asterisk and its explanation do not appear where there is no requirement.
     */
    const columns = gridColumns(slice(), false, NoLocalFlags, {}, noRequiredInput);
    const found = columns.find((c) => c.prop === 'C1');

    const props =
      typeof found?.columnProperties === 'function'
        ? ((found.columnProperties({} as never) ?? {}) as Record<string, unknown>)
        : {};

    expect(props['title']).toBeUndefined();
    expect(String(found?.name ?? '')).not.toContain('*');
  });
});

/** Minimal `h` (snippet) for `columnTemplate`: a node with a class, attributes and children. */
interface Node {
  readonly tag: string;
  readonly props: Record<string, unknown>;
  readonly children: unknown;
}
const h = (tag: string, props: Record<string, unknown>, children: unknown): Node => ({ tag, props, children });

function walk(node: unknown, found: Node[] = []): Node[] {
  if (Array.isArray(node)) node.forEach((child) => walk(child, found));
  else if (node !== null && typeof node === 'object' && 'tag' in node) {
    found.push(node as Node);
    walk((node as Node).children, found);
  }
  return found;
}

function headerOf(columns: ReturnType<typeof gridColumns>, code: string): Node[] {
  const found = columns.find((c) => c.prop === code);
  const template = found?.columnTemplate as ((hh: typeof h, column: unknown) => unknown) | undefined;
  if (template === undefined) throw new Error('немає columnTemplate');
  return walk(template(h, found));
}

function cellProps(columns: ReturnType<typeof gridColumns>, code: string, rowKey: string): Record<string, unknown> {
  const found = columns.find((c) => c.prop === code);
  return (found?.cellProperties as (p: never) => Record<string, unknown>)({ model: { __rowKey: rowKey }, prop: code } as never);
}

describe('DOCUX L2: заголовок і комірка «потрібне значення»', () => {
  it('BUG-13: колонка, обов’язкова лише для частини рядків (методологія), — своя підказка, не «This column is required.»', () => {
    const columns = gridColumns(slice({ columns: [column({ isRequiredByMethodology: true })] }), false, NoLocalFlags, {}, noRequiredInput);
    const props = (columns.find((c) => c.prop === 'C1')?.columnProperties as (p: never) => Record<string, unknown>)(undefined as never);

    expect(String(props['title'])).toContain('columnRequiredSomeRows');
    // ✎ fx-issues-counters-1215: not "the whole column is required" for the reader — only the hint "for some rows".
    expect(props['aria-required']).toBeUndefined();
  });

  it('зірочка — окремий знак `ecr-header-required` (aria-hidden); з порожніми комірками — кнопка з кількістю, що веде до першої', () => {
    const goTo = vi.fn();
    const columns = gridColumns(
      slice({ columns: [column({ isRequired: true })] }),
      false,
      NoLocalFlags,
      {},
      noRequiredInput,
      undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined, undefined,
      { counts: new Map([['C1', 3]]), goTo },
    );
    const nodes = headerOf(columns, 'C1');
    const star = nodes.find((node) => node.props['class'] === 'ecr-header-required');
    expect(star?.children).toBe(' *');
    expect(star?.props['aria-hidden']).toBe('true');

    const count = nodes.find((node) => node.props['class'] === 'ecr-header-required-count');
    expect(count?.children).toBe('3');
    expect(String(count?.props['aria-label'])).toContain('grid.needsInput.columnCount');
    (count?.props['onClick'] as (event: Event) => void)(new Event('click'));
    expect(goTo).toHaveBeenCalledWith('C1');
  });

  it('L2-1: порожня обов’язкова комірка — клас `ecr-cell-needs-input--block`, aria-required/aria-invalid, пояснення в title; старого «!» немає', () => {
    const needs = { blocked: new Map([['R1:C1', 'Required — hint']]), warning: new Map<string, string>() };
    const columns = gridColumns(slice({ columns: [column({ isRequired: true })] }), false, NoLocalFlags, {}, needs);
    const props = cellProps(columns, 'C1', 'R1');

    expect(String(props['class'])).toContain('ecr-cell-needs-input ecr-cell-needs-input--block');
    expect(String(props['class'])).not.toContain('required-input');
    expect(props['data-needs-input']).toBe('block');
    expect(props['aria-required']).toBe('true');
    expect(props['aria-invalid']).toBe('true');
    expect(String(props['title'])).toContain('Required — hint');

    const warn = gridColumns(slice(), false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map([['R1:C1', 'w']]) });
    expect(String(cellProps(warn, 'C1', 'R1')['class'])).toContain('ecr-cell-needs-input--warn');
  });

  it('P-1203: info - те саме слово «Required», але нейтральний клас; не вимога (без aria-required/aria-invalid), пояснення в title', () => {
    const info = gridColumns(slice(), false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map(), info: new Map([['R1:C1', 'neutral hint']]) });
    const props = cellProps(info, 'C1', 'R1');

    expect(String(props['class'])).toContain('ecr-cell-needs-input ecr-cell-needs-input--info');
    expect(String(props['class'])).not.toContain('--warn');
    expect(props['data-needs-input']).toBe('info');
    expect(props['aria-required']).toBeUndefined();
    expect(props['aria-invalid']).toBeUndefined();
    expect(String(props['title'])).toContain('neutral hint');

    // Priority: a requirement (warn) is stronger than a neutral hint on the same cell.
    const both = gridColumns(slice(), false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map([['R1:C1', 'w']]), info: new Map([['R1:C1', 'i']]) });
    expect(String(cellProps(both, 'C1', 'R1')['class'])).toContain('--warn');
  });
});

