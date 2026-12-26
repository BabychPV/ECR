import { describe, expect, it } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { NoLocalFlags } from '../cellState';
import { gridColumns } from '../DocumentGrid';

/*
 * fx-common-column-added-mid-year: the head of a column added after a month was approved says so, names the month and what to do.
 * MUTATION: drop the mark in `gridColumns` - the first two tests are red.
 */
interface VNode {
  readonly tag: string;
  readonly props: Record<string, unknown>;
  readonly children: unknown;
}

const h = (tag: string, props: Record<string, unknown>, children?: unknown): VNode => ({ tag, props, children });

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Column 1',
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

function head(overrides: Partial<ColumnDto>): { readonly text: string; readonly props: Record<string, unknown> } {
  const slice: TableSliceDto = {
    tableInstanceId: 1,
    periodKey: 202601,
    columns: [column(overrides)],
    rows: [{ rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false }],
    cellPermissions: {},
    cellConfirmations: {},
  };
  const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };
  const found = gridColumns(slice, false, NoLocalFlags, {}, noRequiredInput).find((c) => c.prop === 'C1');
  const template = found?.columnTemplate as ((create: unknown) => unknown) | undefined;
  const properties = found?.columnProperties as (() => Record<string, unknown>) | undefined;
  return { text: textOf(template?.(h)), props: properties?.() ?? {} };
}

function textOf(node: unknown): string {
  if (typeof node === 'string') return node;
  if (Array.isArray(node)) return node.map(textOf).join('');
  return typeof node === 'object' && node !== null ? textOf((node as VNode).children) : '';
}

describe('head of a column added after an approval', () => {
  it('the page of the approved month: the column is marked, the hint names the month', () => {
    const { text, props } = head({ addedAfterApprovalOf: [202601], isLeftOut: true });

    expect(text).toContain('⟦grid.columnAfterApproval⟧');
    expect(String(props['title'])).toContain('grid.columnAfterApprovalHint');
    expect(String(props['title'])).toContain(formatPeriodKey(202601));
  });

  it('the page of the year: the head names every approved month and keeps the unit and the requirement', () => {
    const { text, props } = head({ addedAfterApprovalOf: [202601, 202602], unitSymbol: 'kg', isRequired: true });

    expect(text).toContain('kg');
    expect(text).toContain('grid.columnAfterApprovalYear');
    expect(text).toContain(`${formatPeriodKey(202601)}, ${formatPeriodKey(202602)}`);
    expect(String(props['title'])).toContain('grid.columnRequiredHint');
    expect(String(props['title'])).toContain('grid.columnAfterApprovalHint');
    expect(props['aria-required']).toBe('true');
  });

  it('any other column has no mark', () => {
    expect(head({ addedAfterApprovalOf: null, unitSymbol: 'kg' }).text).not.toContain('columnAfterApproval');
    expect(head({}).props['title']).toBeUndefined();
  });
});
