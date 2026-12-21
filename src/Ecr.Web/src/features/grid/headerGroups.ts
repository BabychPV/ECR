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

function pathOf(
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
    for (const group of pathOf(groupIdByCode.get(String(column.prop)), byId)) {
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
    pathOf(groupIdByCode.get(String(column.prop)), byId).filter((group) => !collapsed.has(group.id)),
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

/** Label inset from the edges of the cell's visible part, px. */
const LabelGap = 6;
/** Minimum width of the visible part at which the label is still shown, px. */
const MinVisibleLabelWidth = 28;

/**
 * "Sticky" group label: centres the label over the VISIBLE part of the group cell, not over the whole one (a group
 * wider than the scroll window does not lose its label when its first column went past the edge). CSS `sticky`
 * does not work here — `.header-content` has `overflow: hidden`. The label does not leave the cell.
 *
 * @returns function that removes the listeners.
 */
export function attachStickyGroupLabels(grid: HTMLElement): () => void {
  let frame = 0;
  let scroller: Element | null = null;

  const update = (): void => {
    frame = 0;
    const viewport = (scroller ?? grid.querySelector('revogr-viewport-scroll.rgCol'))?.getBoundingClientRect();

    if (viewport === undefined) return;

    for (const label of grid.querySelectorAll<HTMLElement>(`.${HeaderGroupLabelClass}`)) {
      const cell = label.closest('.rgHeaderCell');

      if (cell === null) continue;

      const box = cell.getBoundingClientRect();
      const visibleLeft = Math.max(box.left, viewport.left);
      const visibleRight = Math.min(box.right, viewport.right);
      // The label naturally sits at the cell's centre (`margin: 0 auto`), so the offset is counted from the cell's centre.
      // `scrollWidth` — the full text width regardless of the current `max-width`.
      const full = label.scrollWidth;
      const available = Math.max(0, Math.min(visibleRight - visibleLeft, box.width) - 2 * LabelGap);
      // The visible part is narrower than the minimum — the label is hidden (we don't show a fragment like "eb"); otherwise it is shrunk with "…".
      const hidden = available < MinVisibleLabelWidth;
      const width = Math.min(full, available);
      const maxWidth = hidden || width >= full ? '' : `${Math.floor(width)}px`;
      const wanted = (visibleLeft + visibleRight) / 2 - (box.left + box.right) / 2;
      // The label does not go beyond the group cell.
      const room = Math.max(0, (box.width - Math.min(full, width)) / 2);
      const shift = Math.round(Math.max(-room, Math.min(room, wanted)));
      const value = shift === 0 ? '' : `translateX(${shift}px)`;

      if (label.style.transform !== value) label.style.transform = value;
      if (label.style.maxWidth !== maxWidth) label.style.maxWidth = maxWidth;
      const visibility = hidden ? 'hidden' : '';
      if (label.style.visibility !== visibility) label.style.visibility = visibility;
    }
  };

  const schedule = (): void => {
    if (frame === 0) frame = requestAnimationFrame(update);
  };

  const bind = (): void => {
    const next = grid.querySelector('revogr-viewport-scroll.rgCol');

    if (next === scroller) return;
    scroller?.removeEventListener('scroll', schedule);
    scroller = next;
    scroller?.addEventListener('scroll', schedule, { passive: true });
  };

  // RevoGrid shifts the header AFTER the scroll event (a style transform), so we also listen to `style`;
  // we ignore the labels' own changes (`transform`, `max-width`, `visibility`) to avoid looping.
  const observer = new MutationObserver((records) => {
    const foreign = records.some(
      (record) => record.type === 'childList' || !(record.target instanceof HTMLElement && record.target.classList.contains(HeaderGroupLabelClass)),
    );

    if (!foreign) return;
    bind();
    schedule();
  });

  observer.observe(grid, { childList: true, subtree: true, attributes: true, attributeFilter: ['style'] });
  window.addEventListener('resize', schedule);
  bind();
  schedule();

  return () => {
    observer.disconnect();
    window.removeEventListener('resize', schedule);
    scroller?.removeEventListener('scroll', schedule);
    if (frame !== 0) cancelAnimationFrame(frame);
  };
}
