import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import { effectiveDefault } from './rowDefaults';

/**
 * Фільтри й сортування рядків таблиці (integ-table-filter-sort, фаза 1).
 *
 * ⛔ Це лише ПОГЛЯД на зріз: модуль повертає порядок `rowKey`, і нічого не пише — ні значень комірок, ні `Ordinal`,
 * ні `RowKey` (AC-D). Жодних запитів до сервера (AC-P): зріз уже в пам'яті браузера.
 * ⛔ Нічого не знає про шаблони: оператори виводяться лише з `ColumnDto.dataType`, ієрархія — з `RowDto.rowKind`.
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
  /** Для `in`: значення (id довідника / `true` / `false` / `''` — порожнє). */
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

export const EmptyQuery: TableQuery = { filters: [], sort: [] };

export function isEmptyQuery(query: TableQuery): boolean {
  return query.filters.length === 0 && query.sort.length === 0;
}

/** Джерела значень поверх зрізу — ті самі, що бачить сітка (правка → підтверджене → комірка → дефолт). */
export interface QueryContext {
  readonly pending?: ReadonlyMap<string, { readonly value: unknown }>;
  readonly overrides?: ReadonlyMap<string, unknown>;
  /** Підпис значення довідника (для сортування й чипів); без нього — саме значення. */
  readonly labelOf?: (column: ColumnDto, value: string) => string;
}

const NumericTypes: ReadonlySet<string> = new Set(['Int', 'Decimal', 'Calculated']);

/** Тип фільтра колонки — лише з `dataType` (Formula без явного типу — за зразком значень). */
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

function isBlank(value: unknown): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim() === '');
}

/** Число з комірки чи з поля вводу (кома або крапка, пробіли-розділювачі); `null` — не число. */
export function parseNumber(value: unknown): number | null {
  if (typeof value === 'number') return Number.isFinite(value) ? value : null;
  if (typeof value !== 'string') return null;
  const text = value.replace(/[\s ]/g, '').replace(',', '.');
  if (text === '' || !/^[+-]?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i.test(text)) return null;
  const parsed = Number(text);

  return Number.isFinite(parsed) ? parsed : null;
}

/** Значення комірки, ЯК ЙОГО ВИДНО в сітці (той самий порядок, що `gridTotals.valueAt`). */
export function shownValue(row: RowDto, column: ColumnDto, context: QueryContext): unknown {
  const key = cellKey(row.rowKey, column.code);
  const edit = context.pending?.get(key);
  if (edit !== undefined) return edit.value;
  if (context.overrides?.has(key) === true) return context.overrides.get(key);

  return row.cells[column.code] ?? effectiveDefault(row, column) ?? '';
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

/** Збирає предикат умови. Умова з незаповненим операндом не обмежує (`null`). */
export function compileFilter(filter: QueryFilter, column: ColumnDto, kind: FilterKind): Predicate | null {
  if (filter.op === 'empty') return isBlank_;
  if (filter.op === 'notEmpty') return (value) => !isBlank_(value);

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

const Collator = new Intl.Collator('en', { numeric: true, sensitivity: 'base' });

interface Compiled {
  readonly column: ColumnDto;
  readonly test: Predicate;
}

/** Колонки зрізу за кодом із типом фільтра (зразок для Formula — перші 50 заповнених рядків). */
export function kindsOf(slice: TableSliceDto, context: QueryContext = {}): Map<string, { column: ColumnDto; kind: FilterKind }> {
  const map = new Map<string, { column: ColumnDto; kind: FilterKind }>();
  for (const column of slice.columns) {
    const sample = column.dataType === 'Formula' ? slice.rows.slice(0, 50).map((row) => shownValue(row, column, context)) : undefined;
    map.set(column.code, { column, kind: filterKindOf(column, sample) });
  }

  return map;
}

export interface QueryResult {
  /** `rowKey` у порядку показу. */
  readonly order: readonly string[];
  /** Показано / усього рядків даних (не Group/Balance/Note). */
  readonly matched: number;
  readonly total: number;
  /** Для рядка-групи: скільки її рядків показано з скількох. */
  readonly groups: ReadonlyMap<string, { readonly shown: number; readonly total: number }>;
  /** Коди колонок з умов/сортування, яких у зрізі немає (прихована колонка): їх умова ігнорується. */
  readonly dropped: readonly string[];
}

/** Рядок, що несе дані (а не структуру): не Group/Header/Balance/Note. */
export function isDataRow(row: Pick<RowDto, 'rowKind'>): boolean {
  const kind = row.rowKind;
  return kind !== 'Group' && kind !== 'Header' && kind !== 'Balance' && kind !== 'Note';
}

function isHead(row: Pick<RowDto, 'rowKind'>): boolean {
  return row.rowKind === 'Group' || row.rowKind === 'Header';
}

/**
 * Застосовує запит до зрізу.
 *
 * Ієрархія за порядком рядків: Group/Header відкриває блок до наступної групи; Balance/Note лишаються з блоком.
 * Група зникає, коли жоден її рядок не збігся; сортування — лише серед рядків даних одного блоку (структурні рядки
 * лишаються на місцях).
 */
export function applyQuery(slice: TableSliceDto, query: TableQuery, context: QueryContext = {}): QueryResult {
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
  const matches = (row: RowDto): boolean => {
    for (const item of compiled) if (!item.test(shownValue(row, item.column, context))) return false;
    return true;
  };

  // Сортувальні ключі — раз на рядок, не на кожне порівняння.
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
  const compareRows = (a: RowDto, b: RowDto): number => {
    const ka = keysOf(a);
    const kb = keysOf(b);
    for (let i = 0; i < sorts.length; i++) {
      const x = ka[i];
      const y = kb[i];
      if (x === y) continue;
      if (x === null || x === undefined) return 1; // порожні — завжди в кінці
      if (y === null || y === undefined) return -1;
      const diff = typeof x === 'number' && typeof y === 'number' ? x - y : Collator.compare(String(x), String(y));
      if (diff !== 0) return diff * sorts[i]!.dir;
    }
    return 0;
  };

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
    if (sorts.length > 0) kept.sort(compareRows);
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

/** Скільки з показаних рядків ТЕПЕР не відповідають умовам (після правок) — для індикатора «Refresh». */
export function countNonMatching(
  slice: TableSliceDto,
  keys: readonly string[],
  query: TableQuery,
  context: QueryContext = {},
): number {
  if (query.filters.length === 0) return 0;
  const kinds = kindsOf(slice, context);
  const tests: Compiled[] = [];
  for (const filter of query.filters) {
    const entry = kinds.get(filter.col);
    const test = entry === undefined ? null : compileFilter(filter, entry.column, entry.kind);
    if (entry !== undefined && test !== null) tests.push({ column: entry.column, test });
  }
  if (tests.length === 0) return 0;
  const byKey = new Map(slice.rows.map((row) => [row.rowKey, row]));
  let count = 0;
  for (const key of keys) {
    const row = byKey.get(key);
    if (row === undefined || !isDataRow(row)) continue;
    if (!tests.every((item) => item.test(shownValue(row, item.column, context)))) count++;
  }

  return count;
}

/** Значення колонки з лічильниками — для умови `in` (до 200 найчастіших; порожнє — під ключем `''`). */
export function distinctValues(
  slice: TableSliceDto,
  column: ColumnDto,
  context: QueryContext = {},
  limit = 200,
): { value: string; count: number }[] {
  const counts = new Map<string, number>();
  for (const row of slice.rows) {
    if (!isDataRow(row)) continue;
    const raw = shownValue(row, column, context);
    const value = isBlank(raw) ? '' : String(raw).toLowerCase() === 'true' || String(raw).toLowerCase() === 'false' ? String(raw).toLowerCase() : String(raw);
    counts.set(value, (counts.get(value) ?? 0) + 1);
  }

  return [...counts].map(([value, count]) => ({ value, count })).sort((a, b) => b.count - a.count).slice(0, limit);
}

/**
 * Наступний стан сортування після кліку по заголовку: asc → desc → знято.
 * Без Shift — єдиний рівень (замінює решту); з Shift — додає/перемикає рівень цієї колонки, решту лишає.
 */
export function nextSort(sort: readonly QuerySort[], col: string, additive: boolean): readonly QuerySort[] {
  const current = sort.find((item) => item.col === col);
  const step = (dir: 'asc' | 'desc' | undefined): QuerySort | null =>
    dir === undefined ? { col, dir: 'asc' } : dir === 'asc' ? { col, dir: 'desc' } : null;
  const next = step(current?.dir);
  if (additive) {
    const rest = sort.filter((item) => item.col !== col);
    if (next === null) return rest;
    return current === undefined ? [...rest, next] : sort.map((item) => (item.col === col ? next : item));
  }

  return next === null ? [] : [next];
}
