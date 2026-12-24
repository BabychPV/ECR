import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import { storedOrDefault } from './rowDefaults';
import { finish, StepRows, type Steps } from './slicedWork';

/**
 * Table row filtering and sorting (integ-table-filter-sort, phase 1).
 *
 * This is only a VIEW over the slice: the module returns a `rowKey` order and writes nothing - no cell values, no
 * `Ordinal`, no `RowKey` (AC-D). No server requests (AC-P): the slice is already in browser memory.
 * It knows nothing about templates: operators come only from `ColumnDto.dataType`, hierarchy only from `RowDto.rowKind` and `RowDto.parentRowKey`.
 */

export type FilterKind = 'number' | 'text' | 'date' | 'set' | 'bool';

export type FilterOp =
  | 'eq' | 'ne' | 'lt' | 'le' | 'gt' | 'ge' | 'between'
  | 'contains' | 'equals' | 'startsWith'
  | 'in' | 'inPeriod'
  | 'empty' | 'notEmpty';

export interface QueryFilter {
  readonly col: string;
  readonly op: FilterOp;
  readonly v?: string;
  readonly v2?: string;
  /** For `in`: values (lookup id / `true` / `false` / `''` for blank). */
  readonly vs?: readonly string[];
}

export interface QuerySort {
  readonly col: string;
  readonly dir: 'asc' | 'desc';
}

export interface TableQuery {
  readonly filters: readonly QueryFilter[];
  readonly sort: readonly QuerySort[];
}

// Small helpers the grid needs eagerly live in `tableQueryBasics.ts` (this engine is lazy); re-exported for engine callers.
import { isDataRow } from './tableQueryBasics';
export { EmptyQuery, isDataRow, isEmptyQuery, nextSort } from './tableQueryBasics';

/** Value sources over the slice - the same the grid shows (pending edit -> confirmed -> cell -> default). */
export interface QueryContext {
  readonly pending?: ReadonlyMap<string, { readonly value: unknown }>;
  readonly overrides?: ReadonlyMap<string, unknown>;
  /** Display label of a lookup value (for sorting and chips); without it the raw value is used. */
  readonly labelOf?: (column: ColumnDto, value: string) => string;
  /** UI language of the reader (`en` / `ru` / `kz`): text sorts by its alphabet. Without it the runtime default is used. */
  readonly locale?: string;
}

const NumericTypes: ReadonlySet<string> = new Set(['Int', 'Decimal', 'Calculated']);

/** Filter kind of a column - only from `dataType` (Formula without an explicit type: inferred from sample values). */
export function filterKindOf(column: ColumnDto, sample?: readonly unknown[]): FilterKind {
  if (NumericTypes.has(column.dataType)) return 'number';
  switch (column.dataType) {
    case 'Date': return 'date';
    case 'Bool': return 'bool';
    case 'Lookup':
    case 'Unit': return 'set';
    case 'Formula': {
      const filled = (sample ?? []).filter((value) => !isBlank(value));
      return filled.length > 0 && filled.every((value) => parseNumber(value) !== null) ? 'number' : 'text';
    }
    default: return 'text';
  }
}

const NumberOps: readonly FilterOp[] = ['eq', 'ne', 'lt', 'le', 'gt', 'ge', 'between', 'empty', 'notEmpty'];
const TextOps: readonly FilterOp[] = ['contains', 'equals', 'startsWith', 'empty', 'notEmpty'];
const DateOps: readonly FilterOp[] = ['between', 'inPeriod', 'empty', 'notEmpty'];
const SetOps: readonly FilterOp[] = ['in', 'empty', 'notEmpty'];

export function operatorsFor(kind: FilterKind): readonly FilterOp[] {
  switch (kind) {
    case 'number': return NumberOps;
    case 'date': return DateOps;
    case 'set':
    case 'bool': return SetOps;
    default: return TextOps;
  }
}

/**
 * Kind a condition is compared as. The kind of a Formula column is only guessed from the rows at hand, and the server has others; its
 * operator is not a guess, so for such a column the operator decides (server: `TableQueryEngine.KindForOp`).
 */
function kindForOp(column: ColumnDto, op: FilterOp, kind: FilterKind): FilterKind {
  if (column.dataType !== 'Formula' || op === 'empty' || op === 'notEmpty') return kind;

  return NumberOps.includes(op) ? 'number' : TextOps.includes(op) ? 'text' : kind;
}

/**
 * Operators to offer for a column. A Formula column: by the first loaded values it has, wherever they are; no value yet, or `current`
 * is of the other kind (a value of that kind came later) - those of numbers and of texts, the server takes both.
 */
export function operatorsOffered(column: ColumnDto, rows: readonly RowDto[], current?: FilterOp): readonly FilterOp[] {
  if (column.dataType !== 'Formula') return operatorsFor(filterKindOf(column));
  const sample: unknown[] = [];
  for (const row of rows) {
    const value = row.cells[column.code];
    if (!isBlank(value) && sample.push(value) === 50) break;
  }
  const ops = operatorsFor(filterKindOf(column, sample));

  return sample.length > 0 && (current === undefined || ops.includes(current)) ? ops : [...NumberOps.filter((op) => !TextOps.includes(op)), ...TextOps];
}

function isBlank(value: unknown): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim() === '');
}

/** Number from a cell or an input field (comma or dot, space separators); `null` if not a number. */
export function parseNumber(value: unknown): number | null {
  if (typeof value === 'number') return Number.isFinite(value) ? value : null;
  if (typeof value !== 'string') return null;
  const text = value.replace(/[\s ]/g, '').replace(',', '.');
  if (text === '' || !/^[+-]?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i.test(text)) return null;
  const parsed = Number(text);

  return Number.isFinite(parsed) ? parsed : null;
}

/** Cell value AS SHOWN in the grid (same precedence as `gridTotals.valueAt`). */
export function shownValue(row: RowDto, column: ColumnDto, context: QueryContext): unknown {
  const key = cellKey(row.rowKey, column.code);
  const edit = context.pending?.get(key);
  if (edit !== undefined) return edit.value;
  if (context.overrides?.has(key) === true) return context.overrides.get(key);

  return storedOrDefault(row, column);
}

function roundedNumber(value: unknown, column: ColumnDto): number | null {
  const parsed = parseNumber(value);
  if (parsed === null || column.scale === null || column.scale === undefined) return parsed;

  return Number(parsed.toFixed(Math.min(Math.max(column.scale, 0), 20)));
}

function textOf(value: unknown): string {
  return value === null || value === undefined ? '' : String(value).toLowerCase();
}

type Predicate = (value: unknown) => boolean;

/** Builds the condition predicate. A condition with an empty operand does not restrict (`null`). */
export function compileFilter(filter: QueryFilter, column: ColumnDto, guessed: FilterKind): Predicate | null {
  if (filter.op === 'empty') return isBlank_;
  if (filter.op === 'notEmpty') return (value) => !isBlank_(value);
  const kind = kindForOp(column, filter.op, guessed);

  if (kind === 'number') {
    const a = parseNumber(filter.v);
    const b = parseNumber(filter.v2);
    if (a === null) return null;
    const num = (value: unknown): number | null => roundedNumber(value, column);
    const cmp = (test: (x: number) => boolean): Predicate => (value) => {
      const x = num(value);
      return x !== null && test(x);
    };
    switch (filter.op) {
      case 'eq': return cmp((x) => x === a);
      case 'ne': return (value) => num(value) !== a;
      case 'lt': return cmp((x) => x < a);
      case 'le': return cmp((x) => x <= a);
      case 'gt': return cmp((x) => x > a);
      case 'ge': return cmp((x) => x >= a);
      case 'between': return b === null ? null : cmp((x) => x >= Math.min(a, b) && x <= Math.max(a, b));
      default: return null;
    }
  }

  if (kind === 'set' || kind === 'bool') {
    const set = new Set((filter.vs ?? []).map((item) => item.toLowerCase()));
    if (filter.op !== 'in' || set.size === 0) return null;

    return (value) => set.has(isBlank_(value) ? '' : String(value).toLowerCase());
  }

  if (kind === 'date') {
    const from = filter.v ?? '';
    const to = filter.v2 ?? '';
    if (filter.op === 'inPeriod') {
      const digits = (filter.v ?? '').replace(/\D/g, '');
      if (digits.length < 6) return null;
      const prefix = `${digits.slice(0, 4)}-${digits.slice(4, 6)}`;
      return (value) => textOf(value).startsWith(prefix);
    }
    if (filter.op !== 'between' || (from === '' && to === '')) return null;

    return (value) => {
      const day = textOf(value).slice(0, 10);
      return day !== '' && (from === '' || day >= from) && (to === '' || day <= to);
    };
  }

  const needle = textOf(filter.v);
  if (needle === '') return null;
  switch (filter.op) {
    case 'equals': return (value) => textOf(value) === needle;
    case 'startsWith': return (value) => textOf(value).startsWith(needle);
    default: return (value) => textOf(value).includes(needle);
  }
}

function isBlank_(value: unknown): boolean {
  return isBlank(value);
}

const Collators = new Map<string, Intl.Collator>();

/** Collator of the reader's language; UI code `kz` is BCP 47 `kk`. One instance per language (construction is not free). */
export function collatorFor(locale: string | undefined): Intl.Collator {
  const tag = locale === 'kz' ? 'kk' : locale ?? '';
  let collator = Collators.get(tag);
  if (collator === undefined) {
    collator = new Intl.Collator(tag === '' ? undefined : tag, { numeric: true, sensitivity: 'base' });
    Collators.set(tag, collator);
  }
  return collator;
}

interface Compiled {
  readonly column: ColumnDto;
  readonly test: Predicate;
}

/** Slice columns by code with their filter kind (Formula sample: the first 50 rows). */
export function kindsOf(slice: TableSliceDto, context: QueryContext = {}): Map<string, { column: ColumnDto; kind: FilterKind }> {
  const map = new Map<string, { column: ColumnDto; kind: FilterKind }>();
  for (const column of slice.columns) {
    const sample = column.dataType === 'Formula' ? slice.rows.slice(0, 50).map((row) => shownValue(row, column, context)) : undefined;
    map.set(column.code, { column, kind: filterKindOf(column, sample) });
  }

  return map;
}

export interface QueryResult {
  /** `rowKey`s in display order. */
  readonly order: readonly string[];
  /** Shown / total data rows (not Group/Balance/Note). */
  readonly matched: number;
  readonly total: number;
  /** For a group row: how many of its rows are shown out of how many. */
  readonly groups: ReadonlyMap<string, { readonly shown: number; readonly total: number }>;
  /** Column codes from filters/sorts that are not in the slice (hidden column): their condition is ignored. */
  readonly dropped: readonly string[];
}

function isHead(row: Pick<RowDto, 'rowKind'>): boolean {
  return row.rowKind === 'Group' || row.rowKind === 'Header';
}

/**
 * Applies the query to the slice.
 *
 * Hierarchy: with `parentRowKey` in the slice - the template tree (`applyTree`, any depth). Without it - row order:
 * Group/Header opens a block until the next group; Balance/Note stay with their block.
 * A group disappears when none of its rows matched; sorting reorders only data rows within one block (structural rows
 * keep their places).
 */
export function applyQuery(slice: TableSliceDto, query: TableQuery, context: QueryContext = {}): QueryResult {
  return finish(applyQuerySteps(slice, query, context));
}

/** Stable merge sort that pauses: a native sort of 30,000 names cannot be interrupted. */
function* sortSteps<T>(items: readonly T[], compare: (a: T, b: T) => number): Steps<T[]> {
  let from: T[] = [];
  for (let at = 0; at < items.length; at += StepRows) {
    from = from.concat(items.slice(at, at + StepRows).sort(compare));
    yield;
  }
  for (let width = StepRows; width < items.length; width *= 2) {
    const to: T[] = [];
    for (let at = 0; at < items.length; at += 2 * width) {
      const middle = Math.min(at + width, items.length);
      const end = Math.min(at + 2 * width, items.length);
      let left = at;
      let right = middle;
      while (left < middle || right < end) {
        const takeLeft = right >= end || (left < middle && compare(from[left]!, from[right]!) <= 0);
        to.push(takeLeft ? from[left++]! : from[right++]!);
        if (to.length % StepRows === 0) yield;
      }
    }
    from = to;
  }

  return from;
}

/** `applyQuery` in steps (rows are tested and sorted in portions). */
export function* applyQuerySteps(slice: TableSliceDto, query: TableQuery, context: QueryContext = {}): Steps<QueryResult> {
  const kinds = kindsOf(slice, context);
  const dropped: string[] = [];
  const compiled: Compiled[] = [];
  for (const filter of query.filters) {
    const entry = kinds.get(filter.col);
    if (entry === undefined) { dropped.push(filter.col); continue; }
    const test = compileFilter(filter, entry.column, entry.kind);
    if (test !== null) compiled.push({ column: entry.column, test });
  }
  const sorts = query.sort.flatMap((sort) => {
    const entry = kinds.get(sort.col);
    if (entry === undefined) { dropped.push(sort.col); return []; }
    return [{ ...entry, dir: sort.dir === 'desc' ? -1 : 1 }];
  });

  const rows = slice.rows;
  const filtering = compiled.length > 0;
  // Rows are tested here, with pauses; below only the ready answer is read.
  const passed = new Set<RowDto>();
  for (let at = 0; at < rows.length; at++) {
    const row = rows[at]!;
    if (isDataRow(row) && compiled.every((item) => item.test(shownValue(row, item.column, context)))) passed.add(row);
    if (at % StepRows === StepRows - 1) yield;
  }
  const matches = (row: RowDto): boolean => passed.has(row);

  // Sort keys are computed once per row, not on every comparison.
  const keyed = new Map<string, unknown[]>();
  const keysOf = (row: RowDto): unknown[] => {
    let keys = keyed.get(row.rowKey);
    if (keys === undefined) {
      keys = sorts.map((sort) => {
        const value = shownValue(row, sort.column, context);
        if (isBlank(value)) return null;
        if (sort.kind === 'number') return roundedNumber(value, sort.column);
        if (sort.kind === 'set') return context.labelOf?.(sort.column, String(value)) ?? String(value);
        return String(value);
      });
      keyed.set(row.rowKey, keys);
    }
    return keys;
  };
  const collator = collatorFor(context.locale);
  const compareRows = (a: RowDto, b: RowDto): number => {
    const ka = keysOf(a);
    const kb = keysOf(b);
    for (let i = 0; i < sorts.length; i++) {
      const x = ka[i];
      const y = kb[i];
      if (x === y) continue;
      if (x === null || x === undefined) return 1; // blanks always last
      if (y === null || y === undefined) return -1;
      const diff = typeof x === 'number' && typeof y === 'number' ? x - y : collator.compare(String(x), String(y));
      if (diff !== 0) return diff * sorts[i]!.dir;
    }
    return 0;
  };

  // One stable order of all shown rows; a block or a group then only compares places in it.
  const place = new Map<RowDto, number>();
  if (sorts.length > 0) {
    const sorted = yield* sortSteps([...passed], compareRows);
    for (const row of sorted) place.set(row, place.size);
    yield;
  }
  const byPlace = (a: RowDto, b: RowDto): number => (place.get(a) ?? 0) - (place.get(b) ?? 0);

  if (rows.some((row) => row.parentRowKey != null)) {
    const tree = applyTree(rows, filtering ? matches : null, sorts.length > 0 ? byPlace : null);
    return { ...tree, dropped };
  }

  const order: string[] = [];
  const groups = new Map<string, { shown: number; total: number }>();
  let matched = 0;
  let total = 0;

  let head: RowDto | null = null;
  let block: RowDto[] = [];
  const out = (h: RowDto | null, rowsOfBlock: RowDto[]): void => {
    const data = rowsOfBlock.filter(isDataRow);
    const kept = filtering ? data.filter(matches) : data.slice();
    const keptSet = new Set(kept.map((row) => row.rowKey));
    if (sorts.length > 0) kept.sort(byPlace);
    total += data.length;
    matched += kept.length;
    if (h !== null) groups.set(h.rowKey, { shown: kept.length, total: data.length });
    const hide = filtering && data.length > 0 && kept.length === 0;
    if (h !== null && !hide) order.push(h.rowKey);
    let slot = 0;
    for (const row of rowsOfBlock) {
      if (isDataRow(row)) {
        if (keptSet.has(row.rowKey)) order.push(kept[slot++]!.rowKey);
        continue;
      }
      if (!hide) order.push(row.rowKey);
    }
  };
  for (const row of rows) {
    if (isHead(row)) {
      out(head, block);
      head = row;
      block = [];
    } else {
      block.push(row);
    }
  }
  out(head, block);

  return { order, matched, total, groups, dropped };
}

/**
 * Parent of every row when the slice carries `parentRowKey` (template `RowDef.ParentRowDefId`), so Group -> Group -> Item
 * nests to any depth. Only a Group/Header row can be a parent. A row whose `parentRowKey` is absent, unknown (e.g. on
 * another page) or would close a cycle falls back to row order: a Group/Header becomes a root, any other row (user-added
 * dynamic rows included) joins the nearest Group/Header above it - the same block it belongs to without the field.
 */
function parentsOf(rows: readonly RowDto[]): Map<string, string | null> {
  const heads = new Set<string>();
  for (const row of rows) if (isHead(row)) heads.add(row.rowKey);
  const parent = new Map<string, string | null>();
  const declared = (row: RowDto): string | null =>
    row.parentRowKey != null && row.parentRowKey !== row.rowKey && heads.has(row.parentRowKey) ? row.parentRowKey : null;
  // Heads first (their chain is needed for the cycle check): a declared parent is kept unless it leads back to the row.
  const byKey = new Map(rows.map((row) => [row.rowKey, row]));
  for (const row of rows) {
    if (!isHead(row)) continue;
    let candidate = declared(row);
    let up = candidate;
    for (let steps = 0; up !== null; steps++) {
      if (up === row.rowKey || steps > heads.size) { candidate = null; break; }
      const above = byKey.get(up);
      up = above === undefined ? null : declared(above);
    }
    parent.set(row.rowKey, candidate);
  }
  let lastHead: string | null = null;
  for (const row of rows) {
    if (isHead(row)) { lastHead = row.rowKey; continue; }
    parent.set(row.rowKey, declared(row) ?? lastHead);
  }

  return parent;
}

/**
 * Tree form of `applyQuery`: a group is shown while any data row of its subtree matches; "k of n" counts data rows of the
 * whole subtree; sorting reorders data rows only among children of one parent, structural children (nested groups,
 * Balance, Note) keep their places. Siblings keep slice order; a subtree follows its group.
 */
function applyTree(
  rows: readonly RowDto[],
  matches: ((row: RowDto) => boolean) | null,
  compare: ((a: RowDto, b: RowDto) => number) | null,
): Omit<QueryResult, 'dropped'> {
  const parent = parentsOf(rows);
  const children = new Map<string | null, RowDto[]>();
  for (const row of rows) {
    const key = parent.get(row.rowKey) ?? null;
    let list = children.get(key);
    if (list === undefined) children.set(key, (list = []));
    list.push(row);
  }
  const groups = new Map<string, { shown: number; total: number }>();

  const visit = (key: string | null, out: string[]): { shown: number; total: number } => {
    const kids = children.get(key) ?? [];
    const data = kids.filter(isDataRow);
    const kept = matches === null ? data.slice() : data.filter(matches);
    const keptSet = new Set(kept.map((row) => row.rowKey));
    if (compare !== null) kept.sort(compare);
    let shown = kept.length;
    let total = data.length;
    let slot = 0;
    for (const row of kids) {
      if (isDataRow(row)) {
        if (keptSet.has(row.rowKey)) out.push(kept[slot++]!.rowKey);
        continue;
      }
      if (!isHead(row)) { out.push(row.rowKey); continue; }
      const sub: string[] = [];
      const count = visit(row.rowKey, sub);
      groups.set(row.rowKey, count);
      shown += count.shown;
      total += count.total;
      if (matches !== null && count.total > 0 && count.shown === 0) continue;
      out.push(row.rowKey);
      for (const item of sub) out.push(item);
    }
    return { shown, total };
  };

  const order: string[] = [];
  const { shown, total } = visit(null, order);

  return { order, matched: shown, total, groups };
}

/** How many shown rows NO LONGER match the conditions (after edits) - for the "Refresh" indicator. */
export function countNonMatching(
  slice: TableSliceDto,
  keys: readonly string[],
  query: TableQuery,
  context: QueryContext = {},
): number {
  return nonMatchingKeys(slice, keys, query, context).size;
}

/** Keys of the shown data rows that NO LONGER match the conditions (after edits) - the row mark and the "Refresh" indicator. */
export function nonMatchingKeys(
  slice: TableSliceDto,
  keys: readonly string[],
  query: TableQuery,
  context: QueryContext = {},
): Set<string> {
  const stale = new Set<string>();
  if (query.filters.length === 0) return stale;
  const kinds = kindsOf(slice, context);
  const tests: Compiled[] = [];
  for (const filter of query.filters) {
    const entry = kinds.get(filter.col);
    const test = entry === undefined ? null : compileFilter(filter, entry.column, entry.kind);
    if (entry !== undefined && test !== null) tests.push({ column: entry.column, test });
  }
  if (tests.length === 0) return stale;
  const byKey = new Map(slice.rows.map((row) => [row.rowKey, row]));
  for (const key of keys) {
    const row = byKey.get(key);
    if (row === undefined || !isDataRow(row)) continue;
    if (!tests.every((item) => item.test(shownValue(row, item.column, context)))) stale.add(key);
  }

  return stale;
}

export interface FacetValue {
  readonly value: string;
  readonly count: number;
}

/**
 * Values of a column for its `in` condition. The number is how many rows would be shown if ONLY this value were chosen here, with all
 * OTHER conditions of the query in force (the column's own conditions are left out). Values that would show nothing stay in the list,
 * last and with 0. ⛔ ALL values: the list on the screen is shortened by the filter editor, which says so and searches over all of them.
 * Blank under key `''`.
 */
export function facetValues(slice: TableSliceDto, column: ColumnDto, query: TableQuery, context: QueryContext = {}): FacetValue[] {
  return finish(facetValuesSteps(slice, column, query, context));
}

export function* facetValuesSteps(
  slice: TableSliceDto,
  column: ColumnDto,
  query: TableQuery,
  context: QueryContext = {},
): Steps<FacetValue[]> {
  const others = query.filters.filter((filter) => filter.col !== column.code);
  const kinds = others.length === 0 ? new Map<string, { column: ColumnDto; kind: FilterKind }>() : kindsOf(slice, context);
  const tests: Compiled[] = [];
  for (const filter of others) {
    const entry = kinds.get(filter.col);
    const test = entry === undefined ? null : compileFilter(filter, entry.column, entry.kind);
    if (entry !== undefined && test !== null) tests.push({ column: entry.column, test });
  }
  const counts = new Map<string, number>();
  for (let at = 0; at < slice.rows.length; at++) {
    if (at % StepRows === StepRows - 1) yield;
    const row = slice.rows[at]!;
    if (!isDataRow(row)) continue;
    const raw = shownValue(row, column, context);
    const text = isBlank(raw) ? '' : String(raw);
    const value = /^(true|false)$/i.test(text) ? text.toLowerCase() : text;
    const shown = tests.every((item) => item.test(shownValue(row, item.column, context)));
    counts.set(value, (counts.get(value) ?? 0) + (shown ? 1 : 0));
  }

  return [...counts].map(([value, count]) => ({ value, count })).sort((a, b) => b.count - a.count);
}

/** Column values with counts over the whole table (no other condition). */
export function distinctValues(slice: TableSliceDto, column: ColumnDto, context: QueryContext = {}): FacetValue[] {
  return facetValues(slice, column, { filters: [], sort: [] }, context);
}

// The row mark is here, in the lazy engine, not in `tableQueryBasics.ts`: a row can only be stale once a filter has been
// applied, i.e. with the engine loaded, so the grid chunk (185 KB gzip budget) does not carry it.

/** `next` if its keys differ from `previous`, otherwise `previous` (keeps the identity — no column rebuild). */
export function sameOrNext(previous: ReadonlySet<string>, next: ReadonlySet<string>): ReadonlySet<string> {
  if (previous.size !== next.size) return next;
  for (const key of next) if (!previous.has(key)) return next;

  return previous;
}

/**
 * ✎ fx-table-filter-row-hatch: the row-level mark of a shown row that no longer matches the filter after an edit.
 *
 * The mark sits on the row's FIRST grid column (the row label, or the first data column when the table has no
 * labels): a side bar (`.ecr-row-stale`, an inset edge — not hatching, see `cellStateMeasured.test.ts`) plus
 * `aria-describedby` to the text "no longer matches the filter". Only the first column's `cellProperties` is wrapped,
 * and only while some row is stale; the other columns and the row models stay as they are.
 */
export function withStaleRowMark(
  columns: ColumnRegular[],
  stale: ReadonlySet<string>,
  describedBy: string,
  rowKeyOf: (model: unknown) => string,
): ColumnRegular[] {
  const first = columns[0];
  if (stale.size === 0 || first === undefined) return columns;
  const inner = first.cellProperties;
  const marked: ColumnRegular = {
    ...first,
    cellProperties: (props) => {
      const base = inner?.(props) ?? {};
      if (!stale.has(rowKeyOf(props.model))) return base;
      const own = base.class;
      const merged =
        typeof own === 'string'
          ? `${own} ecr-row-stale`
          : own !== null && typeof own === 'object'
            ? { ...(own as Record<string, boolean>), 'ecr-row-stale': true }
            : 'ecr-row-stale';

      const described = typeof base['aria-describedby'] === 'string' ? `${base['aria-describedby']} ${describedBy}` : describedBy;

      return { ...base, class: merged, 'data-row-stale': '', 'aria-describedby': described } as typeof base;
    },
  };

  return [marked, ...columns.slice(1)];
}
