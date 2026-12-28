import { useMemo, useState, type JSX, type ReactNode } from 'react';
import { Button, Group, ScrollArea, Table, Text, UnstyledButton } from '@mantine/core';
import { AsyncBoundary, type EmptyHeadingOrder } from '../AsyncBoundary';
import { HiddenCaption } from '../HiddenCaption';
import { useUrlState } from '../useUrlState';
import {
  decimalEquals,
  formatDecimal,
  formatLocale,
  formatNumber,
  normalizeDecimal,
} from '@/shared/format';
import {
  MaxColumns,
  type DataTableColumn,
  type SortKey,
  type SortScalar,
  type SortState,
} from './types';

/**
 * List table of a set (`KIT.md` §6.5, directive No. 15 §2, Layer 3, step
 * `UI-06`).
 *
 * ⛔ **Not RevoGrid.** The document grid is an editor of thousands of cells with its own
 * alignment, state, and clipboard; a list of twenty rows that
 * needs to be sorted and clicked needs none of that. The same
 * component for both tasks would mean every list screen pulls
 * `@revolist/react-datagrid` into its chunk (`D-132`: route budget 250 KB,
 * the tightest is already at 245.6).
 *
 * ⛔ **States — through `AsyncBoundary`, not a custom switch.** This is the main
 * reason the table is a component at all rather than a snippet: fifteen areas
 * have already once diverged on how a failed query looks
 * (`DocumentsPage`: "a red strip on top, below it a table with headers and
 * no rows"). A second state switch next to the existing one is the same
 * divergence, just introduced anew.
 */

/** Table state when there are no rows (`L10`). */
type EmptyKind = 'empty' | 'filtered';

export interface DataTableProps<Row> {
  /** Columns. ⛔ No more than `MaxColumns` (`L5`). */
  readonly columns: readonly DataTableColumn<Row>[];

  /** Rows of the current page; `undefined` — the query has not been made yet. */
  readonly rows: readonly Row[] | undefined;

  /** Row key: it is also the React key and the `selectedKey` value. */
  readonly rowKey: (row: Row) => string;

  /** Whether a query is in progress. */
  readonly isPending?: boolean | undefined;

  /** Query error. */
  readonly error?: unknown;

  /** Retry the query — the error state button (`ErrorAlert`). */
  readonly onRetry?: (() => void) | undefined;

  /**
   * Whether the list is narrowed by a filter.
   *
   * ⛔ `L10`: "the filter found nothing" is a SEPARATE state, not "empty".
   * Only the caller can tell them apart: the table itself sees an empty array in
   * both cases.
   */
  readonly filtered?: boolean | undefined;

  /** Empty state heading: WHAT exactly is empty. */
  readonly emptyTitle?: string | undefined;

  /** Empty state explanation: WHY it is empty and what to do. */
  readonly emptyHint?: string | undefined;

  /** Heading level of the empty state and the "nothing found" state (default 4); 2 - when only an `h1` is above the table. */
  readonly emptyHeadingOrder?: EmptyHeadingOrder | undefined;

  /** Empty state action; the caller hides it when there is no permission. */
  readonly emptyAction?: ReactNode;

  /** Heading of the "filter found nothing" state. */
  readonly noMatchTitle?: string | undefined;

  /** Explanation of the "filter found nothing" state. */
  readonly noMatchHint?: string | undefined;

  /** Reset filters from the "filter found nothing" state. */
  readonly onClearFilters?: (() => void) | undefined;

  /** Label of the reset filters button; see `ClearGlyph`. */
  readonly clearFiltersLabel?: string | undefined;

  /**
   * How many rows exist on the server IN TOTAL.
   *
   * ⚠ Without this number the "N / M" summary is not drawn at all (`D15-06`):
   * "25 / 25" on the first page of cursor pagination would be untrue.
   */
  readonly total?: number | undefined;

  /** Load the next page (server cursor pagination). */
  readonly onShowMore?: (() => void) | undefined;

  /** Label of the "show more" button; see `MoreGlyph`. */
  readonly showMoreLabel?: string | undefined;

  /** Whether the next page is loading right now. */
  readonly isFetchingMore?: boolean | undefined;

  /** Row click — usually opens the details drawer. */
  readonly onRowClick?: ((row: Row) => void) | undefined;

  /**
   * A row with `onRowClick` is keyboard-reachable: `tabindex=0`, Enter/Space = click (PUI-1). Off by default: screens where
   * a cell already has a link to the same action must not get a second Tab stop on the row.
   */
  readonly rowFocusable?: boolean | undefined;

  /**
   * The row's `aria-label`: what this row is for someone who cannot see the screen.
   *
   * ⛔ Returns `null` for a row that does NOT need its own name — and this is not
   * a convenience but a requirement. `aria-label` on a `<tr>` REPLACES the reading of
   * the cells, so a label like "source name" on every row would take from
   * the screen reader the remaining columns and leave only the name. The name is set where the row
   * carries something beyond its cells (a "disabled" mark that is visible only
   * by color or transparency).
   *
   * ⚠ The type was widened with `null` after the FIRST real consumer
   * (`SourcesPage`): with the signature `=> string` the only way to "not set
   * a label" was an empty string, and `aria-label=""` is also an attribute, and
   * it behaves exactly as described above.
   */
  readonly rowLabel?: ((row: Row) => string | null) | undefined;

  /** Key of the selected row. */
  readonly selectedKey?: string | undefined;

  /** Table caption (`<caption>`). */
  readonly caption?: string | undefined;

  /**
   * ✎ DOCUX (UI review 27.11): a screen-reader-only caption — when the table name is already shown by the page heading (Projects:
   * "Projects" under the table read like a forgotten line).
   */
  readonly captionHidden?: boolean | undefined;

  /** Height of the scroll area; without it — height by content (`auto`). */
  readonly height?: number | string | undefined;

  /**
   * Sorting the table OPENS with; without it — server order.
   *
   * ⛔ This is header state, not a presorted array: `aria-sort` and the arrow at start
   * tell the truth about the row order, and a click continues the cycle from it
   * (ascending → descending → server order). Presorting in the screen produced
   * an order the header was silent about (`aria-sort="none"` on an ordered
   * column).
   *
   * ⚠ Read ONCE, on mount — as the initial state value. A later change
   * of the prop does not reset the user's choice.
   */
  readonly defaultSort?: SortState | undefined;

  /**
   * `FR-14.4`: the name of the address parameter that holds the sorting (`?sort=code:desc`).
   *
   * ⚠ Opt-in: without the prop sorting is local state, as before (and the table
   * needs no router). With the prop the user's choice survives reload, "Back", and
   * a sent link (`useUrlState`, `FR-14.29`).
   *
   * ⚠ A match with `defaultSort` removes the parameter (clean address), "server order"
   * when `defaultSort` is present is written as `none`. An unknown column, a non-sortable
   * column, or garbage in the address — silently `defaultSort`, no error.
   */
  readonly urlSortParam?: string | undefined;
}

/** Address parameter value for "server order" when `defaultSort` is set. */
const UrlSortNone = 'none';

function sameSort(a: SortState | null, b: SortState | null): boolean {
  if (a === null || b === null) return a === b;

  return a.key === b.key && a.direction === b.direction;
}

/** Parse `?sort=<key>:<asc|desc>`; anything unknown — `fallback`. */
function parseSortParam<Row>(
  raw: string | null,
  columns: readonly DataTableColumn<Row>[],
  fallback: SortState | null,
): SortState | null {
  if (raw === null) return fallback;
  if (raw === UrlSortNone) return null;

  const at = raw.lastIndexOf(':');
  if (at <= 0) return fallback;

  const key = raw.slice(0, at);
  const direction = raw.slice(at + 1);
  if (direction !== 'asc' && direction !== 'desc') return fallback;

  const column = columns.find((candidate) => candidate.key === key);
  if (column === undefined || !isSortable(column)) return fallback;

  return { key, direction };
}

/** Inverse of `parseSortParam`; `null` — remove the parameter from the address. */
function formatSortParam(sort: SortState | null, fallback: SortState | null): string | null {
  if (sameSort(sort, fallback)) return null;
  if (sort === null) return UrlSortNone;

  return `${sort.key}:${sort.direction}`;
}

/**
 * Default label of the "show more" button.
 *
 * ⛔ This is a SYMBOL, not an English literal, and the reason is procedural: the UI
 * strings live in a catalog on the server (`09-seed.sql`), there is no key for "Show
 * more" there, and this PR cannot add one — the seed is a shared resource
 * of the parallel phase (rule 2 of the "Development Rules"). Three ways out remained:
 * `t('list.showMore')` on a nonexistent key (a screen reader would hear `⟦list.showMore⟧`
 * — `D-138`), an English word hardcoded into all three languages of the product, or
 * a glyph identical in each of them. The third was chosen.
 *
 * ⚠ This is a named gap, not a permanent decision: as soon as the key appears,
 * the caller passes `showMoreLabel={t('…')}` — and not one line of this file
 * changes.
 */
const MoreGlyph = '⌄';

/** Default label of the reset filters button; the reason is in `MoreGlyph`. */
const ClearGlyph = '×';

/** Value of the row's `key` field when the column did not set its own `render`. */
function fieldOf<Row>(row: Row, key: string): unknown {
  if (row === null || typeof row !== 'object') return undefined;

  return (row as Record<string, unknown>)[key];
}

/** The value by which the column is compared. */
function sortKeyOf<Row>(column: DataTableColumn<Row>, row: Row): SortKey {
  if (column.sortValue !== undefined) return column.sortValue(row);

  const raw = fieldOf(row, column.key);

  if (raw === null || raw === undefined) return raw;
  if (typeof raw === 'number' || typeof raw === 'string' || typeof raw === 'boolean') return raw;

  // An object, array, or function has no scalar order; there is nothing to sort by.
  return undefined;
}

/** Whether a value is considered absent for sorting. */
function isMissing(value: SortScalar): boolean {
  return value === null || value === undefined || value === '';
}

/**
 * Whether the sort key is a tuple.
 *
 * ⚠ A custom predicate, not a bare `Array.isArray`: on a `readonly` array it does not
 * narrow the "not an array" branch, and the compiler would leave the tuple in it.
 */
function isTuple(value: SortKey): value is readonly SortScalar[] {
  return Array.isArray(value);
}

/**
 * A decimal from the API arrives as a STRING (`e470777a`), and for a numeric column this
 * means two different breakages at once.
 *
 * ⛔ Sorting: `'10' < '9'` with any collator — i.e. a decimal column
 * is ordered as text, and the "largest value" at the top is not it. The numeric
 * branch of `compareKeys` is rescued by `typeof a === 'number'`, but a string never reaches it.
 *
 * ⛔ Display: `typeof raw === 'number'` likewise does not fire, and instead of
 * `1,234.5` the cell keeps the raw `1234.5000000000` — without thousands
 * separators and with a tail of zeros of the column's scale.
 *
 * ⚠ Both branches are enabled by `column.num`, not by "the string looks like a number": a code like
 * `'007'` also normalizes to a number, and automatic detection would turn
 * it into `7` and reorder the code column into numeric order.
 */

/** How many digits are in the fractional part of the canonical string. */
function scaleOf(canonical: string): number {
  const dot = canonical.indexOf('.');

  return dot < 0 ? 0 : canonical.length - dot - 1;
}

/**
 * A canonical decimal string as an integer of the given scale.
 *
 * ⚠ `bigint`, not `number`: precisely so as not to lose what the server
 * turned `decimal` into a string for. `decimal(28,16)` does not fit in IEEE-754.
 */
function scaled(canonical: string, scale: number): bigint {
  const dot = canonical.indexOf('.');
  const digits = dot < 0 ? canonical : canonical.slice(0, dot) + canonical.slice(dot + 1);

  return BigInt(digits + '0'.repeat(scale - scaleOf(canonical)));
}

/**
 * Order of two decimal strings; `null` — at least one of them is not decimal.
 *
 * ⛔ Parsing — only `normalizeDecimal`, equality — only `decimalEquals`
 * (`shared/format/decimal.ts`): the same unit arrives as `'1'`, `'1.0'`, or
 * `'1.0000000000'` depending on the column scale, and a second normalizer
 * written here would silently diverge from the first.
 */
function compareDecimals(left: string, right: string): number | null {
  const a = normalizeDecimal(left);
  const b = normalizeDecimal(right);

  if (a === null || b === null) return null;
  if (decimalEquals(a, b)) return 0;

  const scale = Math.max(scaleOf(a), scaleOf(b));

  return scaled(a, scale) < scaled(b, scale) ? -1 : 1;
}

/**
 * How many fractional digits a numeric cell of the list shows.
 *
 * ⛔ Three is the `Intl.NumberFormat` DEFAULT, not a new decision: until then here stood
 * `new Intl.NumberFormat(locale)` with no options, and a value with four digits already
 * went to the screen rounded (`1234.1235` → `1,234.124`). The number is named
 * explicitly precisely because the silent default did not say so.
 *
 * ⛔ The policy is exactly this because the neighboring numeric cell is drawn with `formatNumber(raw)`
 * also with no options: a second fractional-part policy would give one column
 * two different formats of the same concept.
 *
 * ⚠ This is NOT the same ceiling as in the reporting snapshot (`SnapshotRowsModal`, `D15-09`,
 * ten digits). The difference existed even before the copies were merged into one place; now it
 * remains, but is visible — as a separate argument, not a separate function.
 *
 * ⛔ The default was deliberately NOT changed along with the introduction of `exact`: how many digits the
 * list shows is an open human decision. A column that rounding harms
 * opts out of it by name (`DataTableColumn.exact`).
 */
const CellFractionCeiling = 3;

/**
 * Comparison of two column values taking direction into account.
 *
 * ⛔ Direction is applied INSIDE, not by multiplying the result from outside, and
 * precisely because of blanks: empty values must stay AT THE END in both
 * ascending and descending order. An outer `* -1` would lift them to the top — i.e.
 * the very first sort on a column with gaps would hide all filled rows
 * under a pile of empty ones, doing exactly the opposite of why it was clicked.
 *
 * ⚠ Strings are compared by `Intl.Collator` with the PRODUCT locale, not by the `<` operator: in
 * Kazakh and Russian the letter order does not match UTF-16 codes, and
 * `'Ae' < 'B'` would give an order that exists in no alphabet.
 *
 * ⚠ `numeric` (`column.num`) enables NUMERIC comparison of decimal strings, and
 * only that: in a text column the same switch would reorder codes.
 * An unrecognized value in a numeric column falls back to the collator, otherwise a row that
 * is not a number would vanish from the order entirely.
 */
function compareKeys(
  a: SortKey,
  b: SortKey,
  sign: number,
  collator: Intl.Collator,
  numeric: boolean,
): number {
  // A tuple is compared element by element; each element follows the same rules, including
  // gaps at the end. A scalar against a tuple is treated as a one-element tuple.
  if (isTuple(a) || isTuple(b)) {
    const left: readonly SortScalar[] = isTuple(a) ? a : [a];
    const right: readonly SortScalar[] = isTuple(b) ? b : [b];

    for (let index = 0; index < Math.max(left.length, right.length); index += 1) {
      const order = compareKeys(left[index], right[index], sign, collator, numeric);

      if (order !== 0) return order;
    }

    return 0;
  }

  const aMissing = isMissing(a);
  const bMissing = isMissing(b);

  if (aMissing || bMissing) {
    if (aMissing && bMissing) return 0;

    return aMissing ? 1 : -1;
  }

  if (typeof a === 'number' && typeof b === 'number') return (a - b) * sign;
  if (typeof a === 'boolean' && typeof b === 'boolean') return (Number(a) - Number(b)) * sign;

  if (numeric) {
    const order = compareDecimals(String(a), String(b));

    if (order !== null) return order * sign;
  }

  return collator.compare(String(a), String(b)) * sign;
}

/**
 * Next sort state on click: ascending → descending → server
 * order.
 *
 * ⚠ The third click leads to `null`, not back to `defaultSort`: otherwise a column of the
 * initial order could never be "released" — it would cycle
 * ascending ↔ descending, and the server order would become unreachable.
 */
function nextSort(current: SortState | null, key: string): SortState | null {
  if (current === null || current.key !== key) return { key, direction: 'asc' };
  if (current.direction === 'asc') return { key, direction: 'desc' };

  return null;
}

/** Value of `aria-sort` for the column header. */
function ariaSort(current: SortState | null, key: string): 'ascending' | 'descending' | 'none' {
  if (current === null || current.key !== key) return 'none';

  return current.direction === 'asc' ? 'ascending' : 'descending';
}

/** Whether this column can be sorted by. */
function isSortable<Row>(column: DataTableColumn<Row>): boolean {
  return column.sortable !== false;
}

/** Sort state that the holder (local state or the address) feeds to the table. */
interface SortBinding {
  readonly sort: SortState | null;
  readonly onSortChange: (next: SortState | null) => void;
}

/**
 * ⚠ Two holders are two COMPONENTS, not a conditional hook: `useUrlState` requires
 * a router, while the local table (all existing callers, tests without a router) does not
 * have one. A conditional hook call in one body would violate the rules of hooks.
 */
export function DataTable<Row>(props: DataTableProps<Row>): JSX.Element {
  return props.urlSortParam === undefined ? (
    <LocalSortTable<Row> {...props} />
  ) : (
    <UrlSortTable<Row> {...props} urlSortParam={props.urlSortParam} />
  );
}

function LocalSortTable<Row>(props: DataTableProps<Row>): JSX.Element {
  const [sort, setSort] = useState<SortState | null>(props.defaultSort ?? null);

  return <DataTableView<Row> {...props} sort={sort} onSortChange={setSort} />;
}

function UrlSortTable<Row>(props: DataTableProps<Row> & { readonly urlSortParam: string }): JSX.Element {
  const [raw, setRaw] = useUrlState(props.urlSortParam);
  const fallback = props.defaultSort ?? null;
  const sort = parseSortParam(raw, props.columns, fallback);

  return (
    <DataTableView<Row>
      {...props}
      sort={sort}
      onSortChange={(next) => {
        setRaw(formatSortParam(next, fallback));
      }}
    />
  );
}

function DataTableView<Row>({
  columns,
  rows,
  rowKey,
  isPending = false,
  error = null,
  onRetry,
  filtered = false,
  emptyTitle,
  emptyHint,
  emptyHeadingOrder,
  emptyAction,
  noMatchTitle,
  noMatchHint,
  onClearFilters,
  clearFiltersLabel = ClearGlyph,
  total,
  onShowMore,
  showMoreLabel = MoreGlyph,
  isFetchingMore = false,
  onRowClick,
  rowFocusable,
  rowLabel,
  selectedKey,
  caption,
  captionHidden,
  height,
  sort,
  onSortChange,
}: DataTableProps<Row> & SortBinding): JSX.Element {
  /*
   * ⛔ `L5` throws an EXCEPTION in development mode instead of writing to the console (`KIT.md`
   * §6.5 says "a console warning" — directive No. 15 §0 deliberately
   * tightened this). The reason is named in the directive itself: `src/test/setup.ts` does
   * NOT guard the console, so no one would see a warning — neither in the suite nor in
   * any of the seven gates. A rule that cannot go red is not a rule.
   *
   * ⛔ In the built app — do NOT throw. An eighth column does not make the page
   * unusable: it makes it inconvenient. A white screen instead of the list of
   * documents because someone added a column would cost the user
   * more than the defect the rule catches.
   *
   * ⚠ The check is in the render body, not in the module: columns arrive as a prop and
   * can change (the "show technical fields" toggle).
   */
  if (import.meta.env.DEV && columns.length > MaxColumns) {
    throw new Error(
      `DataTable: ${String(columns.length)} колонок, межа L5 — ${String(MaxColumns)}. ` +
        'Решта полів належить шухляді подробиць рядка (KIT.md §1.7, директива №15 §0).',
    );
  }

  const collator = useMemo(() => new Intl.Collator(formatLocale()), []);

  const sorted = useMemo<readonly Row[] | undefined>(() => {
    if (rows === undefined || sort === null) return rows;

    const column = columns.find((candidate) => candidate.key === sort.key);
    if (column === undefined || !isSortable(column)) return rows;

    const sign = sort.direction === 'asc' ? 1 : -1;

    /*
     * ⛔ A copy, not `rows.sort()`: the array belongs to the TanStack Query cache, and
     * in-place sorting would silently shuffle data that other consumers of the same
     * key consider immutable.
     */
    return [...rows].sort((left, right) =>
      compareKeys(
        sortKeyOf(column, left),
        sortKeyOf(column, right),
        sign,
        collator,
        column.num === true,
      ),
    );
  }, [rows, sort, columns, collator]);

  const kind: EmptyKind = filtered ? 'filtered' : 'empty';

  /*
   * ⛔ `L10`: "empty" and "the filter found nothing" are DIFFERENT screens. The difference
   * is not cosmetic: in the first case there is nothing to work with yet and the right action is
   * "create"; in the second the data exists and the only useful action is to reset the filter.
   * An identical screen for both cases leads the user to create something they
   * already have.
   */
  const clearButton =
    onClearFilters === undefined ? undefined : (
      <Button variant="default" onClick={onClearFilters} data-table-clear-filters="true">
        {clearFiltersLabel}
      </Button>
    );

  const stateTitle = kind === 'filtered' ? noMatchTitle : emptyTitle;
  const stateHint = kind === 'filtered' ? noMatchHint : emptyHint;
  const stateAction = kind === 'filtered' ? clearButton : emptyAction;

  const shown = sorted?.length ?? 0;

  /*
   * ⚠ The "show more" button disappears as soon as everything is shown: a button that adds
   * nothing is the same dead-end screen as "retry" on a permission
   * denial (`AsyncBoundary`).
   */
  const hasMore = onShowMore !== undefined && total !== undefined && shown < total;

  return (
    <div data-table-state={isPending ? 'loading' : shown > 0 ? 'data' : kind}>
      <AsyncBoundary<readonly Row[]>
        isPending={isPending}
        error={error}
        data={sorted}
        isEmpty={(page) => page.length === 0}
        emptyTitle={stateTitle}
        emptyHint={stateHint}
        emptyHeadingOrder={emptyHeadingOrder}
        emptyAction={stateAction}
        skeleton="table"
        onRetry={onRetry}
      >
        {(page) => (
          <>
            {/*
             * ⚠ `ScrollArea` around the table (`KIT.md` §6.5: "the table lives in
             * its own overflow"), not page scrolling: otherwise the sticky
             * header would stick relative to the window, and on horizontal
             * scrolling of a narrow screen the header would move separately from the data.
             */}
            <ScrollArea type="auto" {...(height === undefined ? {} : { h: height })}>
              {/*
               * ⚠ The header is pinned by the CLASS `ecr-sticky-head`
               * (`shared/theme/motion.css`), not by its own style: this class is already
               * used on twenty tables of the app, and a second pinning
               * written here would diverge from it on the very first change of the
               * background token.
               */}
              {/* ⚠ Row highlight is the `--ecr-hover` token, not Mantine gray (`dark-5` = #3b3b3b): on it
                  the muted second line had 4.34:1 (live run batch-2-a, defect 5). */}
              <Table striped highlightOnHover highlightOnHoverColor="var(--ecr-hover)" className="ecr-sticky-head">
                {caption !== undefined && (captionHidden === true ? <HiddenCaption>{caption}</HiddenCaption> : <Table.Caption>{caption}</Table.Caption>)}

                <Table.Thead>
                  <Table.Tr>
                    {columns.map((column) => (
                      <HeaderCell
                        key={column.key}
                        column={column}
                        sort={sort}
                        onSort={() => {
                          onSortChange(nextSort(sort, column.key));
                        }}
                      />
                    ))}
                  </Table.Tr>
                </Table.Thead>

                <Table.Tbody>
                  {page.map((row) => {
                    const key = rowKey(row);

                    return (
                      <Table.Tr
                        key={key}
                        data-row-key={key}
                        data-selected={selectedKey === key ? 'true' : undefined}
                        // ⚠ `?? undefined`, not `?? ''`: an empty string also
                        // sets the attribute, and `aria-label=""` on `<tr>` leaves the
                        // row without an accessible name instead of letting the
                        // screen reader read the cells.
                        aria-label={(rowLabel === undefined ? null : rowLabel(row)) ?? undefined}
                        style={{ cursor: onRowClick === undefined ? 'default' : 'pointer' }}
                        // PUI-1: a row that is opened only by click is unreachable from the keyboard. `rowFocusable` (a screen option, in whose
                        // cells there is NO link to the same action) gives the row tabindex=0 and Enter/Space = click. An event from a
                        // nested element (menu, checkbox, link) does not open the row: `target === currentTarget`.
                        tabIndex={rowFocusable === true && onRowClick !== undefined ? 0 : undefined}
                        onKeyDown={
                          rowFocusable === true && onRowClick !== undefined
                            ? (event) => {
                                if (event.target !== event.currentTarget) return;
                                if (event.key !== 'Enter' && event.key !== ' ') return;
                                event.preventDefault();
                                onRowClick(row);
                              }
                            : undefined
                        }
                        onClick={
                          onRowClick === undefined
                            ? undefined
                            : () => {
                                onRowClick(row);
                              }
                        }
                      >
                        {columns.map((column) => (
                          <Table.Td
                            key={column.key}
                            align={column.num === true ? 'right' : undefined}
                            {...(column.num === true || column.mono === true
                              ? { ff: 'monospace' }
                              : {})}
                          >
                            <Cell column={column} row={row} />
                          </Table.Td>
                        ))}
                      </Table.Tr>
                    );
                  })}
                </Table.Tbody>
              </Table>
            </ScrollArea>

            {/*
             * "Showing N of M · Show more" (`KIT.md` §6.5) on top of the server's CURSOR
             * pagination: a page has no number, so there is no list of
             * pages here — only "how many are already visible" and "give more".
             *
             * ⛔ `D15-06`: without `total` nothing is drawn. A total "25 / 25"
             * on the first page of a cursor query would be a falsehood, not
             * a placeholder.
             */}
            {total !== undefined && (
              <Group justify="center" gap="xs" mt="sm">
                <Text size="sm" c="dimmed" data-table-count="true">
                  {`${formatNumber(shown)} / ${formatNumber(total)}`}
                </Text>

                {hasMore && (
                  <Button
                    variant="default"
                    loading={isFetchingMore}
                    onClick={onShowMore}
                    data-table-show-more="true"
                  >
                    {showMoreLabel}
                  </Button>
                )}
              </Group>
            )}
          </>
        )}
      </AsyncBoundary>
    </div>
  );
}

/**
 * Header of one column.
 *
 * ⚠ The sort state is carried by `aria-sort` — a standard attribute that the screen reader
 * announces itself. The arrow next to it is `aria-hidden`: otherwise the button name would change
 * from "Code" to "Code ▲", and the screen reader would re-read the column every time, although
 * only the direction changed.
 */
function HeaderCell<Row>({
  column,
  sort,
  onSort,
}: {
  readonly column: DataTableColumn<Row>;
  readonly sort: SortState | null;
  readonly onSort: () => void;
}): JSX.Element {
  const sortable = isSortable(column);
  const active = sort !== null && sort.key === column.key;

  return (
    <Table.Th
      scope="col"
      title={column.title}
      aria-sort={sortable ? ariaSort(sort, column.key) : undefined}
      {...(column.minWidth === undefined ? {} : { miw: column.minWidth })}
    >
      {sortable ? (
        <UnstyledButton
          type="button"
          onClick={onSort}
          data-sort-key={column.key}
          data-sort-active={String(active)}
        >
          {column.label}
          {active && <span aria-hidden="true">{sort.direction === 'asc' ? ' ▲' : ' ▼'}</span>}
        </UnstyledButton>
      ) : (
        column.label
      )}
    </Table.Th>
  );
}

/**
 * Cell content.
 *
 * ⛔ `D15-06`: an item without data is NOT DRAWN — no dash, no placeholder.
 * `KIT.md` §6.5 prescribes that a column draws "—" on `null`; directive No. 15 lifts this,
 * and the difference is substantive: a dash is a statement "it is empty here", which in
 * half the cases is untrue (the value did not load, the field is not in the
 * list projection). Where absence really needs to be shown, the column
 * itself shows it with its `render` — as `Timestamp` already does with its
 * `fallback`.
 */
function Cell<Row>({
  column,
  row,
}: {
  readonly column: DataTableColumn<Row>;
  readonly row: Row;
}): JSX.Element | null {
  if (column.render !== undefined) return <>{column.render(row)}</>;

  const raw = fieldOf(row, column.key);

  if (raw === null || raw === undefined) return null;

  const magnitude = column.num === true;

  /*
   * ⛔ `exact` — before any formatting: the value goes to the screen verbatim.
   * A string — as it came (including the column scale), `number` — `String`, without
   * `Intl`. Only this way the multiplier `0.4535923700` does not become `0.454`.
   */
  if (magnitude && column.exact === true) {
    if (typeof raw === 'string' || typeof raw === 'number') return <>{String(raw)}</>;
  }

  /*
   * ⛔ `formatNumber` — only for a MAGNITUDE (`num`). Until now there was an unconditional
   * `formatNumber(raw)` here, and the identifier `1234` in a column without `num` went to the
   * screen as `1,234` — a number that does not exist in the database. Screens worked around this with their own
   * `render: String(…)`; now a column that did not say `num` shows the number as is.
   */
  if (typeof raw === 'number') return <>{magnitude ? formatNumber(raw) : String(raw)}</>;

  if (typeof raw === 'string') {
    // ⛔ Numeric column only: `'007'` in a code column would also be normalized — and
    // would end up on screen as a seven.
    if (magnitude) {
      const shown = formatDecimal(raw, undefined, CellFractionCeiling);

      if (shown !== null) return <>{shown}</>;
    }

    return <>{raw}</>;
  }

  // Boolean, object, array: have no scalar display — `render` draws them.
  return null;
}
