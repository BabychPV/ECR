import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';

/**
 * UI-24: the unit of measurement is the second line in the column header (mockup
 * `docs/design/hybrid`, "Fuel gas / 10³ m³"), while the full text "Name, unit"
 * stays in `name` and in the screen-reader text.
 */

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Fuel gas',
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

function slice(columns: ColumnDto[]): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns,
    rows: [{ rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false }],
    cellPermissions: {},
    cellConfirmations: {},
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

/** Markup the template would build, without Stencil: `h` assembles the tree. */
interface Node {
  readonly tag: string;
  readonly cls: string;
  readonly children: readonly (Node | string)[];
}

function h(tag: string, props: { class?: string } | null, children?: unknown): Node {
  const list = Array.isArray(children) ? children : children === undefined ? [] : [children];

  return { tag, cls: props?.class ?? '', children: list as (Node | string)[] };
}

function textOf(node: Node | string | undefined): string {
  if (node === undefined) return '';
  return typeof node === 'string' ? node : node.children.map(textOf).join('');
}

function header(columns: ReturnType<typeof gridColumns>): Node | null {
  const found = columns.find((c) => c.prop === 'C1');
  if (found?.columnTemplate === undefined) return null;

  return (found.columnTemplate as unknown as (create: typeof h) => Node)(h);
}

describe('gridColumns — одиниця другим рядком у заголовку (UI-24)', () => {
  it('колонка з одиницею: назва й одиниця — окремі рядки, текст для читалки «Назва, одиниця»', () => {
    const node = header(gridColumns(slice([column({ unitSymbol: '10³ m³' })]), false, NoLocalFlags, {}, noRequiredInput));

    expect(node).not.toBeNull();
    const parts = (node as Node).children as Node[];

    expect(parts.map((part) => part.cls)).toEqual(['ecr-header-name', 'ecr-header-sr', 'ecr-header-unit']);
    expect(textOf(parts[0])).toBe('Fuel gas');
    expect(textOf(parts[2])).toBe('10³ m³');
    expect(textOf(node as Node)).toBe('Fuel gas, 10³ m³');
  });

  it('зірочка обов\'язковості лишається біля назви', () => {
    const node = header(
      gridColumns(slice([column({ unitSymbol: 'kg', isRequired: true })]), false, NoLocalFlags, {}, noRequiredInput),
    );

    expect(textOf(((node as Node).children as Node[])[0])).toBe('Fuel gas *');
  });

  it('a name alone has the same markup, so it takes a second line and is not cut in a column as wide as its longest word (F412)', () => {
    const columns = gridColumns(slice([column()]), false, NoLocalFlags, {}, noRequiredInput);
    const node = header(columns);

    expect(node?.cls).toBe('ecr-header-two-line');
    expect((node?.children as Node[]).map((part) => part.cls)).toEqual(['ecr-header-name']);
    expect(textOf(node as Node)).toBe('Fuel gas');
    expect(String(columns.find((c) => c.prop === 'C1')?.name)).toBe('Fuel gas');
  });
});
