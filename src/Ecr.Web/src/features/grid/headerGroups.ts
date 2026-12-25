import type { ColumnData, ColumnGrouping, ColumnRegular } from '@revolist/revogrid';

/**
 * Group column headers (up to 3 levels) above the column row.
 *
 * Contract: `TableSliceDto.headerGroups` — a flat list of groups (`id`, `parentId`, `label`),
 * `ColumnDto.headerGroupId` — the column's deepest group. The server guarantees contiguity: one group is
 * one continuous span of columns, so the tree is built in one pass.
 *
 * RevoGrid (4.11) has no rowspan: columns without a group (or with a smaller depth) get EMPTY
 * group-row cells above them. They are covered by the column cell itself: the class `ecr-hg-up-N`
 * raises it N rows up (`headerGroups.css`). This was verified with a spike; `columnProperties`
 * returns ONLY `class` — a returned `style` breaks hydration.
 */

export interface HeaderGroupInput {
  readonly id: number;
  readonly parentId?: number | null;
  readonly label: string;
}

export interface HeaderGroupColumnInput {
  readonly code: string;
  readonly headerGroupId?: number | null;
  /** Column name without unit and asterisk (`ColumnDto.header`) - for collapsing a group with the same name. */
  readonly header?: string | null;
}

/** Depth limit from the contract (`maxHeaderGroupDepth`). */
export const MaxHeaderGroupDepth = 3;

/** Class of the group node (a group-row cell) and the label inside it. */
export const HeaderGroupCellClass = 'ecr-hg-grp';
export const HeaderGroupLabelClass = 'ecr-hg-label';

type Props = Record<string, unknown>;
type PropsFn = (...args: never[]) => unknown;

/** Group path label for the screen reader: "Group / Subgroup". */
export const PathSeparator = ' / ';

/** The groups a column stands under, the outer one first. */
export function groupPathOf(
  groupId: number | null | undefined,
  byId: ReadonlyMap<number, HeaderGroupInput>,
): readonly HeaderGroupInput[] {
  const path: HeaderGroupInput[] = [];
  const seen = new Set<number>();
  let current = groupId ?? null;

  while (current !== null && !seen.has(current) && path.length < MaxHeaderGroupDepth) {
    const group = byId.get(current);

    if (group === undefined) break;
    seen.add(current);
    path.unshift(group);
    current = group.parentId ?? null;
  }

  return path;
}

function mergeClass(base: unknown, extra: string): string {
  if (typeof base === 'string') return `${base} ${extra}`.trim();
  if (base !== null && typeof base === 'object') {
    const names = Object.entries(base as Record<string, unknown>)
      .filter(([, on]) => Boolean(on))
      .map(([name]) => name);

    return [...names, extra].join(' ');
  }

  return extra;
}

function withSpan(column: ColumnRegular, up: number, path: readonly HeaderGroupInput[]): ColumnRegular {
  const original = column.columnProperties as PropsFn | undefined;
  const originalTemplate = column.columnTemplate;
  const pathText = path.map((group) => group.label).join(PathSeparator);

  const columnProperties = ((...args: never[]) => {
    const base = (original?.(...args) ?? {}) as Props;
    const extra = up > 0 ? `ecr-hg-col ecr-hg-span ecr-hg-up-${up}` : 'ecr-hg-col';

    return { ...base, class: mergeClass(base.class, extra) };
  }) as unknown as ColumnRegular['columnProperties'];

  const columnTemplate =
    path.length === 0
      ? originalTemplate
      : ((h: Parameters<NonNullable<ColumnRegular['columnTemplate']>>[0], props: Parameters<NonNullable<ColumnRegular['columnTemplate']>>[1]) =>
          h('span', { class: 'ecr-hg-leaf' }, [
            // The screen reader hears the group path before the column name; eyes see it in the group row.
            h('span', { class: 'ecr-header-sr' }, `${pathText}: `),
            originalTemplate === undefined ? String(column.name ?? '') : originalTemplate(h, props),
          ])) as ColumnRegular['columnTemplate'];

  return {
    ...column,
    columnProperties,
    ...(columnTemplate === undefined ? {} : { columnTemplate }),
  } as ColumnRegular;
}

interface OpenGroup {
  readonly group: HeaderGroupInput;
  readonly node: ColumnGrouping & { children: (ColumnGrouping | ColumnRegular)[] };
  readonly span: { columns: number };
}

const normalizedLabel = (value: unknown): string => String(value ?? '').trim().toLocaleLowerCase();

/**
 * ✎ doc-header-1366-3 (Water Report): a group of ONE column whose name matches the group name ("January" above "January"),
 * is not needed - the column stays a single header row ("January, m3"), not two identical ones.
 */
function redundantGroupIds(
  gridColumns: readonly ColumnRegular[],
  groups: readonly HeaderGroupInput[],
  groupIdByCode: ReadonlyMap<string, number | null>,
  byId: ReadonlyMap<number, HeaderGroupInput>,
  headerByCode: ReadonlyMap<string, string | null>,
): ReadonlySet<number> {
  const columnsOf = new Map<number, ColumnRegular[]>();
  const hasChildGroup = new Set<number>();

  for (const group of groups) if (group.parentId !== null && group.parentId !== undefined) hasChildGroup.add(group.parentId);

  for (const column of gridColumns) {
    for (const group of groupPathOf(groupIdByCode.get(String(column.prop)), byId)) {
      columnsOf.set(group.id, [...(columnsOf.get(group.id) ?? []), column]);
    }
  }

  const redundant = new Set<number>();

  for (const group of groups) {
    const only = columnsOf.get(group.id);

    if (only?.length === 1 && !hasChildGroup.has(group.id) && normalizedLabel(headerByCode.get(String(only[0]?.prop)) ?? only[0]?.name) === normalizedLabel(group.label)) {
      redundant.add(group.id);
    }
  }

  return redundant;
}

/**
 * Turns a flat list of grid columns into a `ColumnData` tree. Columns that are not data
 * columns (`code` absent from `columns`, e.g. the row-label column) stay without a group.
 *
 * Without groups (empty `groups` or no column refers to a group) EXACTLY the
 * input array is returned — a grid with one header row does not change.
 */
export function withHeaderGroups(
  gridColumns: readonly ColumnRegular[],
  groups: readonly HeaderGroupInput[] | null | undefined,
  columns: readonly HeaderGroupColumnInput[],
): ColumnData {
  if (groups === null || groups === undefined || groups.length === 0) return gridColumns as ColumnRegular[];

  const byId = new Map(groups.map((group) => [group.id, group] as const));
  const groupIdByCode = new Map(columns.map((column) => [column.code, column.headerGroupId ?? null] as const));
  const headerByCode = new Map(columns.map((column) => [column.code, column.header ?? null] as const));
  const collapsed = redundantGroupIds(gridColumns, groups, groupIdByCode, byId, headerByCode);
  const paths = gridColumns.map((column) =>
    groupPathOf(groupIdByCode.get(String(column.prop)), byId).filter((group) => !collapsed.has(group.id)),
  );
  const depth = paths.reduce((max, path) => Math.max(max, path.length), 0);

  if (depth === 0) return gridColumns as ColumnRegular[];

  const result: (ColumnGrouping | ColumnRegular)[] = [];
  const stack: OpenGroup[] = [];
  const target = (): (ColumnGrouping | ColumnRegular)[] => stack[stack.length - 1]?.node.children ?? result;

  gridColumns.forEach((column, index) => {
    const path = paths[index] ?? [];
    let common = 0;

    while (common < stack.length && common < path.length && stack[common]?.group.id === path[common]?.id) common += 1;
    stack.length = common;

    for (const group of path.slice(common)) {
      const span = { columns: 0 };
      const node = {
        name: group.label,
        children: [] as (ColumnGrouping | ColumnRegular)[],
        columnTemplate: (h: (tag: string, props: Props, children: string) => unknown) =>
          h('span', { class: HeaderGroupLabelClass }, group.label),
        // `aria-colspan` is read at draw time, when all children have already been added.
        columnProperties: () => ({ class: HeaderGroupCellClass, 'aria-colspan': span.columns }),
      } as unknown as OpenGroup['node'];

      target().push(node);
      stack.push({ group, node, span });
    }

    for (const open of stack) open.span.columns += 1;

    target().push(withSpan(column, depth - path.length, path));
  });

  return result;
}
