// Consumer: PM-07 (permit pages: row form, paste from Excel, wide table).
import { useLayoutEffect, useMemo, useRef, useState, type JSX, type KeyboardEvent, type ReactNode, type RefObject } from 'react';
import { SegmentedControl, VisuallyHidden } from '@mantine/core';
import { formatDate } from '@/shared/format/datetime';
import { columnGrouping, formatDecimalReadable, formatNumber, type DecimalGrouping } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { HiddenCaption } from '@/shared/ui/HiddenCaption';
import { isEmptyCell, type PermitCellValue, type PermitColumn, type PermitRow } from '../lib/columns';
import {
  collapsedForMode,
  defaultCollapsed,
  groupNames,
  groupSpans,
  isWide,
  summaryValue,
  toggleGroup,
  visibleItems,
  type ColumnMode,
  type VisibleItem,
} from '../lib/wideTable';
import './permitDefTable.css';

export interface PermitTotals {
  /** Label in the first column of the totals row: "Σ all 43 rows". */
  readonly label: string;
  /** Totals by numeric column code; a column without an entry stays empty. */
  readonly sums: Readonly<Record<string, number>>;
}

export interface PermitDefTableProps {
  readonly columns: readonly PermitColumn[];
  readonly rows: readonly PermitRow[];
  /** Table name: `<caption>` for the reader and the name of the scrollable area. */
  readonly caption: string;
  readonly totals?: PermitTotals | undefined;
  /** Click on a row (or Enter/Space on it) — open the row drawer. */
  readonly onRowClick?: ((row: PermitRow) => void) | undefined;
  /** Warning for a cell: message text or `null`. */
  readonly warnCell?: ((row: PermitRow, column: PermitColumn) => string | null) | undefined;
  /** Which mode to start from. Default: wide table — `grouped`, narrow — `all`. */
  readonly initialMode?: ColumnMode | undefined;
}

/**
 * A number in a cell — in a shared readable form (person 25.11: "there is not enough room for numbers in permits"): ≤ 7 significant digits,
 * without trailing zeros, without exponent, grouping — one per column (`useColumnGrouping`); the exact value is in the
 * cell tooltip (`exactOf`). Previously a fraction was cut to 3/5 digits, and `0.0000025` g/s was shown as `0`.
 */
function exactOf(column: PermitColumn, value: PermitCellValue, grouping: DecimalGrouping): string | undefined {
  if (column.type !== 'number' || isEmptyCell(value)) return undefined;
  const readable = formatDecimalReadable(value, undefined, undefined, grouping);
  return readable?.rounded === true ? readable.exact : undefined;
}

/** Full text for the tooltip of a text cell: on screen it is limited to two lines (permitDefTable.css). */
function fullTextOf(column: PermitColumn, value: PermitCellValue): string | undefined {
  if (column.type === 'number' || column.type === 'bool' || column.type === 'date' || isEmptyCell(value)) return undefined;
  return String(value);
}

function readableSum(sum: number, grouping: DecimalGrouping): string {
  return formatDecimalReadable(sum, undefined, undefined, grouping)?.text ?? formatNumber(sum);
}

/**
 * Thousands grouping PER COLUMN (card number-format-consistent, 25.11: "75,123.46" next to "9123.456"): if at least one
 * column value or its total has an integer part ≥ 10 000 — the separator in all values from 1 000, otherwise nowhere.
 * The key — column code or `s-<group>` for a collapsed group.
 */
function useColumnGrouping(
  items: readonly VisibleItem[],
  rows: readonly PermitRow[],
  totals: PermitTotals | undefined,
): ReadonlyMap<string, DecimalGrouping> {
  return useMemo(() => {
    const map = new Map<string, DecimalGrouping>();
    for (const item of items) {
      if (item.kind === 'summary') {
        map.set(`s-${item.group}`, columnGrouping(rows.map((row) => summaryValue(row, item.columns))));
      } else if (item.column.type === 'number') {
        const code = item.column.code;
        map.set(code, columnGrouping([...rows.map((row) => row[code]), totals?.sums[code]]));
      }
    }
    return map;
  }, [items, rows, totals]);
}

function formatCell(column: PermitColumn, value: PermitCellValue, grouping: DecimalGrouping): ReactNode {
  if (isEmptyCell(value)) return null;

  switch (column.type) {
    case 'number':
      if (typeof value !== 'number') return String(value);
      return formatDecimalReadable(value, undefined, undefined, grouping)?.text ?? formatNumber(value);
    case 'date': {
      // ⚠ `formatDate` itself reads `YYYY-MM-DD` as local midnight (a calendar date without time),
      // so the day does not shift; a zone must not be set here — it would shift it.
      const text = formatDate(String(value));
      return text === '' ? String(value) : text;
    }
    case 'bool':
      return value === true ? t('permits.table.yes') : value === false ? t('permits.table.no') : String(value);
    default:
      return String(value);
  }
}

function Chevron(): JSX.Element {
  return (
    <svg width={12} height={12} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} aria-hidden="true" focusable="false">
      <path d="M9 6l6 6-6 6" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

/**
 * Width of the sticky first column → `--pm-first-w` on the table. The labels of the other columns (`.pm-stick`) stick to
 * THIS boundary, not to the edge of the area: otherwise on horizontal scroll a column that half slid under the first one
 * shows the tail of the text in the body and an empty space in the header (the label is hidden under the first column). Defect 02.11.
 */
function useFirstColumnWidth(layout: unknown): RefObject<HTMLTableElement | null> {
  const ref = useRef<HTMLTableElement | null>(null);
  useLayoutEffect(() => {
    const table = ref.current;
    const first = table?.querySelector<HTMLElement>('thead tr.pm-cols > .pm-first');
    if (table === null || first === null || first === undefined) return undefined;
    // The group row may be taller than 30 px (group button): then the sticky column row would slide under it.
    const groups = table.querySelector<HTMLElement>('thead tr.pm-grp');
    const apply = (): void => {
      table.style.setProperty('--pm-first-w', `${String(first.getBoundingClientRect().width)}px`);
      if (groups !== null) table.style.setProperty('--pm-grp-height', `${String(groups.getBoundingClientRect().height)}px`);
    };
    apply();
    if (typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(apply);
    observer.observe(first);
    if (groups !== null) observer.observe(groups);
    return () => observer.disconnect();
  }, [layout]);
  return ref;
}

/** Whether the item is numeric (a `number` column or a total of a purely numeric group). */
function isNumericItem(item: VisibleItem): boolean {
  return item.kind === 'summary' ? item.columns.every((column) => column.type === 'number') : item.column.type === 'number';
}

/**
 * Where the TAIL of numeric columns starts (person 25.11: "there is not enough room for numbers in permits"): they are pinned on the right,
 * so with long text only the text part scrolls and the numbers are always visible. `items.length` — there is no tail.
 */
function trailingNumericStart(items: readonly VisibleItem[]): number {
  let start = items.length;
  while (start > 1 && isNumericItem(items[start - 1]!)) start -= 1;
  return start;
}

/** Share of the area width that pinned numbers may take; more — do not pin (narrow screen, 375 px). */
const MaxPinnedShare = 0.5;

/**
 * Pins the tail of numeric columns on the right: for each cell with `data-pin` (0 — rightmost) computes the `right` offset as
 * the sum of widths of pinned columns further right. If together they are wider than `MaxPinnedShare` of the area — does not pin (at 375 px
 * pinned numbers would cover all the text; there the table just scrolls).
 */
function usePinnedNumbers(
  tableRef: RefObject<HTMLTableElement | null>,
  regionRef: RefObject<HTMLDivElement | null>,
  layout: unknown,
): void {
  useLayoutEffect(() => {
    const table = tableRef.current;
    const region = regionRef.current;
    if (table === null || region === null) return undefined;
    const apply = (): void => {
      const heads = Array.from(table.querySelectorAll<HTMLElement>('thead tr.pm-cols > [data-pin]'));
      const widths = new Map<string, number>();
      for (const head of heads) widths.set(head.dataset['pin'] ?? '', head.getBoundingClientRect().width);
      const total = [...widths.values()].reduce((sum, width) => sum + width, 0);
      const pin = heads.length > 0 && total <= region.clientWidth * MaxPinnedShare;
      table.dataset['pin'] = pin ? 'on' : 'off';
      const offsets = new Map<string, string>();
      let right = 0;
      for (let k = 0; k < heads.length; k++) {
        offsets.set(String(k), `${String(right)}px`);
        right += widths.get(String(k)) ?? 0;
      }
      for (const cell of Array.from(table.querySelectorAll<HTMLElement>('[data-pin]'))) {
        cell.style.right = pin ? (offsets.get(cell.dataset['pin'] ?? '') ?? '') : '';
      }
    };
    apply();
    if (typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(apply);
    observer.observe(region);
    observer.observe(table);
    return () => observer.disconnect();
  }, [tableRef, regionRef, layout]);
}

function summaryHeader(item: Extract<VisibleItem, { kind: 'summary' }>): string {
  return item.columns.every((column) => column.type === 'number')
    ? t('permits.table.sumOf', { count: item.columns.length })
    : t('permits.table.groupCount', { count: item.columns.length });
}

/**
 * Wide permit table by COLUMN DESCRIPTION (mockup `DefTable`): any number of columns,
 * groups collapse into one total column. Two sticky header bands (group row + column
 * row), a sticky first column (row header), totals at the bottom, required empty cells
 * marked with the word "Required", warnings — with background and text for the reader.
 *
 * Keyboard: group buttons — `aria-expanded`; the scrollable area and (with `onRowClick`) each row
 * are focusable by Tab, Enter/Space on a row opens it. The "Grouped / All columns" toggle
 * appears only in a wide table (> 12 columns).
 */
export function PermitDefTable({
  columns,
  rows,
  caption,
  totals,
  onRowClick,
  warnCell,
  initialMode,
}: PermitDefTableProps): JSX.Element {
  const wide = isWide(columns);
  const startMode: ColumnMode = initialMode ?? (wide ? 'grouped' : 'all');
  const [mode, setMode] = useState<ColumnMode>(startMode);
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() =>
    initialMode === undefined ? defaultCollapsed(columns) : collapsedForMode(columns, initialMode),
  );

  const items = useMemo(() => visibleItems(columns, collapsed), [columns, collapsed]);
  const hasGroups = useMemo(() => groupNames(columns).length > 0, [columns]);
  const spans = useMemo(() => groupSpans(items), [items]);
  const tableRef = useFirstColumnWidth(items);
  const regionRef = useRef<HTMLDivElement | null>(null);
  usePinnedNumbers(tableRef, regionRef, items);
  const groupingOf = useColumnGrouping(items, rows, totals);
  const grouping = (key: string): DecimalGrouping => groupingOf.get(key) ?? 'never';
  const pinStart = trailingNumericStart(items);
  /** `data-pin` of the cell of column `index` (0 — rightmost pinned) or `undefined`. */
  const pinOf = (index: number): number | undefined => (index >= pinStart ? items.length - 1 - index : undefined);
  /** Left edge of the pinned band — with a line. */
  const edgeOf = (index: number): '' | undefined => (index === pinStart && pinStart < items.length ? '' : undefined);

  function onKeyDown(event: KeyboardEvent<HTMLTableRowElement>, row: PermitRow): void {
    if (event.target !== event.currentTarget) return;
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      onRowClick?.(row);
    }
  }

  return (
    <div>
      {wide && (
        <div className="pm-table-bar">
          <SegmentedControl
            size="xs"
            aria-label={t('permits.table.columns')}
            value={mode}
            onChange={(value) => {
              const next: ColumnMode = value === 'all' ? 'all' : 'grouped';
              setMode(next);
              setCollapsed(collapsedForMode(columns, next));
            }}
            data={[
              { value: 'grouped', label: t('permits.table.grouped') },
              { value: 'all', label: t('permits.table.allColumns') },
            ]}
          />
        </div>
      )}

      <div className="pm-tw" role="region" aria-label={caption} tabIndex={0} ref={regionRef}>
        <table className="pm-t" ref={tableRef}>
          <HiddenCaption>{caption}</HiddenCaption>
          <thead>
            {hasGroups && (
              <tr className="pm-grp">
                {spans.map((span) =>
                  span.group === null ? (
                    <td key={`g-${span.start}`} colSpan={span.span} className={span.start === 0 ? 'pm-first' : undefined} />
                  ) : (
                    <th key={`g-${span.start}`} colSpan={span.span} scope="colgroup">
                      <button
                        type="button"
                        className="pm-gbtn"
                        aria-expanded={!collapsed.has(span.group)}
                        onClick={() => {
                          const group = span.group;
                          if (group !== null) setCollapsed((current) => toggleGroup(current, group));
                        }}
                      >
                        <Chevron />
                        {span.group}
                        {collapsed.has(span.group) && (
                          <span className="pm-faint">{t('permits.table.groupCount', { count: columnsInGroup(columns, span.group) })}</span>
                        )}
                      </button>
                    </th>
                  ),
                )}
              </tr>
            )}
            <tr className="pm-cols">
              {items.map((item, index) => {
                if (item.kind === 'summary') {
                  return (
                    <th key={`s-${item.group}`} scope="col" className="num" data-pin={pinOf(index)} data-pin-edge={edgeOf(index)}>
                      <span className="pm-stick">{summaryHeader(item)}</span>
                    </th>
                  );
                }
                const { column } = item;
                const label = (
                  <>
                    {column.label}
                    {column.unit !== undefined && <span className="pm-faint">{` ${column.unit}`}</span>}
                    {column.required === true && column.derived !== true && (
                      <>
                        <span aria-hidden="true">{' *'}</span>
                        <VisuallyHidden>{`, ${t('permits.table.required')}`}</VisuallyHidden>
                      </>
                    )}
                  </>
                );
                return (
                  <th
                    key={column.code}
                    scope="col"
                    className={`${column.type === 'number' ? 'num' : ''} ${index === 0 ? 'pm-first' : ''}`.trim()}
                    title={column.code}
                    data-pin={pinOf(index)}
                    data-pin-edge={edgeOf(index)}
                  >
                    {index === 0 ? label : <span className="pm-stick">{label}</span>}
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr
                key={row.id}
                tabIndex={onRowClick === undefined ? undefined : 0}
                data-clickable={onRowClick === undefined ? undefined : ''}
                onClick={onRowClick === undefined ? undefined : () => onRowClick(row)}
                onKeyDown={onRowClick === undefined ? undefined : (event) => onKeyDown(event, row)}
              >
                {items.map((item, index) => {
                  if (item.kind === 'summary') {
                    const sum = summaryValue(row, item.columns);
                    return (
                      <td key={`s-${item.group}`} className="num" data-pin={pinOf(index)} data-pin-edge={edgeOf(index)}>
                        {sum === null ? (
                          <span className="pm-faint pm-stick">…</span>
                        ) : (
                          <span className="pm-stick" title={formatDecimalReadable(sum, undefined, undefined, grouping(`s-${item.group}`))?.exact}>
                            {readableSum(sum, grouping(`s-${item.group}`))}
                          </span>
                        )}
                      </td>
                    );
                  }

                  const { column } = item;
                  const value = row[column.code];
                  const missing = column.required === true && column.derived !== true && isEmptyCell(value);
                  const warning = missing || warnCell === undefined ? null : warnCell(row, column);
                  const shown = formatCell(column, value, grouping(column.code));
                  const classes = [
                    column.type === 'number' ? 'num' : 'pm-text',
                    column.derived === true ? 'pm-derived' : '',
                    missing ? 'pm-bad' : '',
                    warning !== null ? 'pm-warn' : '',
                  ]
                    .filter(Boolean)
                    .join(' ');
                  const content = missing ? (
                    <span>{t('permits.table.required')}</span>
                  ) : shown === null ? (
                    <span className="pm-faint">—</span>
                  ) : (
                    shown
                  );

                  // The first cell of the row is its header (`th scope="row"`), the rest are data.
                  const Cell = index === 0 ? 'th' : 'td';
                  return (
                    <Cell
                      key={column.code}
                      scope={index === 0 ? 'row' : undefined}
                      className={index === 0 ? `${classes} pm-first`.trim() : classes}
                      data-required-empty={missing ? 'true' : undefined}
                      data-pin={pinOf(index)}
                      data-pin-edge={edgeOf(index)}
                      title={warning ?? exactOf(column, value, grouping(column.code)) ?? fullTextOf(column, value)}
                    >
                      {index === 0 ? content : <span className="pm-stick">{content}</span>}
                      {warning !== null && <VisuallyHidden>{`. ${warning}`}</VisuallyHidden>}
                    </Cell>
                  );
                })}
              </tr>
            ))}
          </tbody>
          {totals !== undefined && (
            <tfoot>
              <tr>
                {items.map((item, index) => {
                  if (item.kind === 'summary') return <td key={`s-${item.group}`} data-pin={pinOf(index)} data-pin-edge={edgeOf(index)} />;
                  if (index === 0) {
                    return (
                      <th key={item.column.code} scope="row" className="pm-first">
                        {totals.label}
                      </th>
                    );
                  }
                  const sum = totals.sums[item.column.code];
                  return (
                    <td key={item.column.code} className="num" data-pin={pinOf(index)} data-pin-edge={edgeOf(index)}>
                      {sum === undefined ? null : (
                        <span className="pm-stick" title={formatDecimalReadable(sum, undefined, undefined, grouping(item.column.code))?.exact}>
                          {readableSum(sum, grouping(item.column.code))}
                        </span>
                      )}
                    </td>
                  );
                })}
              </tr>
            </tfoot>
          )}
        </table>
      </div>
    </div>
  );
}

function columnsInGroup(columns: readonly PermitColumn[], group: string): number {
  return columns.filter((column) => column.group === group).length;
}
