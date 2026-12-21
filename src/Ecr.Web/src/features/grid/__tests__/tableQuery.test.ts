import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import {
  applyQuery,
  collatorFor,
  countNonMatching,
  distinctValues,
  filterKindOf,
  nextSort,
  operatorsFor,
  parseNumber,
  type FilterOp,
  type QueryFilter,
  type TableQuery,
} from '../tableQuery';

/**
 * integ-table-filter-sort: движок фільтрів/сортування. Головний доказ — РІВНІСТЬ з прямолінійною еталонною реалізацією
 * (наївний прохід по тих самих даних) для кожного типу колонки й оператора: швидкий шлях, що віддає інші рядки, —
 * дефект, а не прискорення.
 */

function rng(seed: number): () => number {
  let s = seed;
  return () => {
    s = (s * 1664525 + 1013904223) % 4294967296;
    return s / 4294967296;
  };
}

function col(code: string, dataType: string, id: number, extra: Partial<ColumnDto> = {}): ColumnDto {
  return {
    code, dataType, defaultValue: null, displayFormat: null, header: code, id, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null, ...extra,
  } as ColumnDto;
}

const Columns: ColumnDto[] = [
  col('I', 'Int', 1), col('D', 'Decimal', 2, { scale: 2 }), col('S', 'String', 3), col('L', 'Lookup', 4, { lookupRegistryDefId: 7 }),
  col('FN', 'Formula', 5), col('FT', 'Formula', 6), col('C', 'Calculated', 7), col('B', 'Bool', 8), col('DT', 'Date', 9), col('U', 'Unit', 10),
];

function makeRows(count: number, seed: number, kinds = false): RowDto[] {
  const r = rng(seed);
  const words = ['alpha', 'Beta', 'gamma', 'Delta', 'epsilon', 'Зета', 'ета'];
  const pick = <T,>(items: T[]): T => items[Math.floor(r() * items.length)]!;
  const blank = (v: unknown): unknown => (r() < 0.12 ? null : v);
  const rows: RowDto[] = [];
  for (let i = 0; i < count; i++) {
    const kind = kinds ? (i % 7 === 0 ? 'Group' : i % 7 === 6 ? 'Balance' : 'Item') : 'Item';
    rows.push({
      rowKey: `r${i}`, rowKind: kind, ordinal: i, label: null, isOrphaned: false, rowVersion: 'v',
      cells: {
        I: blank(String(Math.floor(r() * 50) - 10)),
        D: blank((r() * 100 - 20).toFixed(3)),
        S: blank(pick(words) + ' ' + Math.floor(r() * 9)),
        L: blank(String(1 + Math.floor(r() * 5))),
        FN: blank((r() * 10).toFixed(2)),
        FT: blank(pick(words)),
        C: blank((Math.floor(r() * 20) / 2).toString()),
        B: blank(r() < 0.5 ? 'true' : 'false'),
        DT: blank(`2026-${String(1 + Math.floor(r() * 12)).padStart(2, '0')}-${String(1 + Math.floor(r() * 28)).padStart(2, '0')}`),
        U: blank(String(1 + Math.floor(r() * 3))),
      },
    } as unknown as RowDto);
  }
  return rows;
}

function slice(rows: RowDto[]): TableSliceDto {
  return { columns: Columns, rows, periodKey: 202601, tableInstanceId: 1 } as unknown as TableSliceDto;
}

// ── еталон: максимально прямолінійний ──
const num = (v: unknown, c: ColumnDto): number | null => {
  if (v === null || v === undefined || v === '') return null;
  const n = Number(String(v).replace(',', '.'));
  if (Number.isNaN(n)) return null;
  return c.scale === null || c.scale === undefined ? n : Number(n.toFixed(c.scale));
};
function refMatch(row: RowDto, f: QueryFilter, c: ColumnDto, kind: string): boolean {
  const v = row.cells[c.code] ?? null;
  const blank = v === null || v === '';
  if (f.op === 'empty') return blank;
  if (f.op === 'notEmpty') return !blank;
  if (kind === 'number') {
    const x = num(v, c); const a = Number(f.v); const b = Number(f.v2);
    if (x === null) return f.op === 'ne';
    switch (f.op) {
      case 'eq': return x === a; case 'ne': return x !== a; case 'lt': return x < a; case 'le': return x <= a;
      case 'gt': return x > a; case 'ge': return x >= a; case 'between': return x >= Math.min(a, b) && x <= Math.max(a, b);
    }
  }
  if (kind === 'text') {
    const s = String(v ?? '').toLowerCase(); const n = (f.v ?? '').toLowerCase();
    if (f.op === 'contains') return s.indexOf(n) >= 0;
    if (f.op === 'equals') return s === n;
    if (f.op === 'startsWith') return s.slice(0, n.length) === n;
  }
  if (kind === 'set' || kind === 'bool') return (f.vs ?? []).map((x) => x.toLowerCase()).includes(blank ? '' : String(v).toLowerCase());
  if (kind === 'date') {
    if (blank) return false;
    const d = String(v).slice(0, 10);
    if (f.op === 'between') return d >= (f.v ?? '') && (f.v2 === '' || d <= (f.v2 ?? '~'));
    if (f.op === 'inPeriod') return d.slice(0, 7) === `${f.v!.slice(0, 4)}-${f.v!.slice(4, 6)}`;
  }
  return false;
}
// Same as the engine without a locale: the runtime default.
const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
function refRun(s: TableSliceDto, q: TableQuery, kindOf: (c: ColumnDto) => string): string[] {
  let rows = s.rows.filter((row) =>
    q.filters.every((f) => refMatch(row, f, Columns.find((c) => c.code === f.col)!, kindOf(Columns.find((c) => c.code === f.col)!))));
  rows = rows.map((row, i) => ({ row, i })).sort((x, y) => {
    for (const so of q.sort) {
      const c = Columns.find((cc) => cc.code === so.col)!;
      const kind = kindOf(c);
      const a = x.row.cells[c.code] ?? null; const b = y.row.cells[c.code] ?? null;
      const ab = a === null || a === ''; const bb = b === null || b === '';
      if (ab && bb) continue;
      if (ab) return 1; if (bb) return -1;
      const d = kind === 'number' ? num(a, c)! - num(b, c)! : collator.compare(String(a), String(b));
      if (d !== 0) return so.dir === 'asc' ? d : -d;
    }
    return x.i - y.i;
  }).map((e) => e.row);
  return rows.map((r) => r.rowKey);
}
const kindOfRef = (c: ColumnDto): string => (c.code === 'FN' ? 'number' : filterKindOf(c));

const Cases: QueryFilter[] = [
  ...(['eq', 'ne', 'lt', 'le', 'gt', 'ge'] as FilterOp[]).flatMap((op) => ['I', 'D', 'FN', 'C'].map((col) => ({ col, op, v: '5' }))),
  ...['I', 'D', 'FN', 'C'].map((col) => ({ col, op: 'between' as FilterOp, v: '8', v2: '2' })),
  ...(['contains', 'equals', 'startsWith'] as FilterOp[]).flatMap((op) => ['S', 'FT'].map((col) => ({ col, op, v: op === 'equals' ? 'beta' : 'Et' }))),
  { col: 'L', op: 'in', vs: ['2', '4'] }, { col: 'U', op: 'in', vs: ['1', ''] }, { col: 'B', op: 'in', vs: ['true'] }, { col: 'B', op: 'in', vs: ['false', ''] },
  { col: 'DT', op: 'between', v: '2026-03-01', v2: '2026-06-30' }, { col: 'DT', op: 'inPeriod', v: '202605' },
  ...Columns.flatMap((c) => (['empty', 'notEmpty'] as FilterOp[]).map((op) => ({ col: c.code, op }))),
];

describe('tableQuery: рівність з еталоном', () => {
  const data = slice(makeRows(500, 11));
  // FN у зрізі — числова формула; FT — текстова (за зразком).
  it.each(Cases.map((f, i) => [`${f.col}.${f.op}#${i}`, f] as const))('фільтр %s', (_name, filter) => {
    const q: TableQuery = { filters: [filter], sort: [] };
    const got = applyQuery(data, q).order;
    expect(got).toEqual(refRun(data, q, kindOfRef));
  });

  it.each(Columns.map((c) => c.code))('сортування за %s в обидва боки, порожні в кінці', (code) => {
    for (const dir of ['asc', 'desc'] as const) {
      const q: TableQuery = { filters: [], sort: [{ col: code, dir }] };
      expect(applyQuery(data, q).order).toEqual(refRun(data, q, kindOfRef));
    }
  });

  it('кілька умов + два рівні сортування', () => {
    const q: TableQuery = {
      filters: [{ col: 'I', op: 'ge', v: '0' }, { col: 'S', op: 'contains', v: 'a' }, { col: 'L', op: 'in', vs: ['1', '2', '3'] }],
      sort: [{ col: 'L', dir: 'asc' }, { col: 'D', dir: 'desc' }],
    };
    expect(applyQuery(data, q).order).toEqual(refRun(data, q, kindOfRef));
    expect(applyQuery(data, q).matched).toBeGreaterThan(0);
  });

  it('випадкові запити (200) збігаються з еталоном', () => {
    const r = rng(5);
    for (let n = 0; n < 200; n++) {
      const filters = Array.from({ length: 1 + Math.floor(r() * 3) }, () => Cases[Math.floor(r() * Cases.length)]!);
      const sort = [{ col: Columns[Math.floor(r() * Columns.length)]!.code, dir: r() < 0.5 ? 'asc' : 'desc' } as const];
      const q: TableQuery = { filters, sort };
      expect(applyQuery(data, q).order).toEqual(refRun(data, q, kindOfRef));
    }
  });
});

describe('tableQuery: тип визначає оператори (AC-U)', () => {
  it('набір операторів і тип залежать лише від dataType', () => {
    expect(operatorsFor(filterKindOf(col('x', 'Int', 1)))).toContain('between');
    expect(operatorsFor(filterKindOf(col('x', 'Bool', 1)))).toEqual(['in', 'empty', 'notEmpty']);
    expect(operatorsFor(filterKindOf(col('x', 'Lookup', 1)))).toEqual(['in', 'empty', 'notEmpty']);
    expect(operatorsFor(filterKindOf(col('x', 'Unit', 1)))).toEqual(['in', 'empty', 'notEmpty']);
    expect(operatorsFor(filterKindOf(col('x', 'Date', 1)))).toContain('inPeriod');
    expect(operatorsFor(filterKindOf(col('x', 'String', 1)))).toContain('contains');
    expect(filterKindOf(col('x', 'Formula', 1), ['1', '2,5'])).toBe('number');
    expect(filterKindOf(col('x', 'Formula', 1), ['1', 'abc'])).toBe('text');
  });

  it('число розбирається з комою й пробілами; сміття — null', () => {
    expect(parseNumber('1 234,5')).toBe(1234.5);
    expect(parseNumber('н/д')).toBeNull();
    expect(parseNumber('')).toBeNull();
  });

  it('порівняння — за округленим до Scale (як видно)', () => {
    const rows = [{ rowKey: 'a', rowKind: 'Item', cells: { D: '1.004' } }, { rowKey: 'b', rowKind: 'Item', cells: { D: '1.006' } }] as unknown as RowDto[];
    expect(applyQuery(slice(rows), { filters: [{ col: 'D', op: 'eq', v: '1' }], sort: [] }).order).toEqual(['a']);
  });

  it('умова на відсутню (приховану) колонку ігнорується й повідомляється', () => {
    const r = applyQuery(slice(makeRows(5, 1)), { filters: [{ col: 'NOPE', op: 'eq', v: '1' }], sort: [] });
    expect(r.order).toHaveLength(5);
    expect(r.dropped).toEqual(['NOPE']);
  });

  it('умова без операнда нічого не обмежує', () => {
    expect(applyQuery(slice(makeRows(5, 1)), { filters: [{ col: 'I', op: 'gt', v: '' }], sort: [] }).order).toHaveLength(5);
  });
});

describe('tableQuery: ієрархія й незмінність (AC-1, AC-D)', () => {
  const rows = (): RowDto[] => [
    { rowKey: 'g1', rowKind: 'Group', cells: {} }, { rowKey: 'a', rowKind: 'Item', cells: { I: '3' } }, { rowKey: 'b', rowKind: 'Item', cells: { I: '1' } },
    { rowKey: 'bal1', rowKind: 'Balance', cells: {} },
    { rowKey: 'g2', rowKind: 'Group', cells: {} }, { rowKey: 'c', rowKind: 'Item', cells: { I: '9' } }, { rowKey: 'bal2', rowKind: 'Balance', cells: {} },
  ] as unknown as RowDto[];

  it('група лишається, коли збігся нащадок; Balance — з групою; решта зникає', () => {
    const r = applyQuery(slice(rows()), { filters: [{ col: 'I', op: 'ge', v: '5' }], sort: [] });
    expect(r.order).toEqual(['g2', 'c', 'bal2']);
    expect(r.groups.get('g1')).toEqual({ shown: 0, total: 2 });
    expect(r.groups.get('g2')).toEqual({ shown: 1, total: 1 });
  });

  it('сортування лише серед рядків одного батька; Group і Balance на місцях', () => {
    const r = applyQuery(slice(rows()), { filters: [], sort: [{ col: 'I', dir: 'asc' }] });
    expect(r.order).toEqual(['g1', 'b', 'a', 'bal1', 'g2', 'c', 'bal2']);
  });

  it('запит не змінює зріз: ні рядків, ні Ordinal, ні RowKey', () => {
    const data = slice(makeRows(200, 3, true));
    const before = JSON.stringify(data);
    applyQuery(data, { filters: [{ col: 'I', op: 'gt', v: '0' }], sort: [{ col: 'D', dir: 'desc' }] });
    expect(JSON.stringify(data)).toBe(before);
    Object.freeze(data.rows);
    expect(() => applyQuery(data, { filters: [], sort: [{ col: 'S', dir: 'asc' }] })).not.toThrow();
  });

  it('значення — ПОКАЗАНЕ: правка перекриває комірку, дефолт рядка — порожню', () => {
    const data = slice([{ rowKey: 'x', rowKind: 'Item', cells: { I: '1' } }, { rowKey: 'y', rowKind: 'Item', cells: {}, defaults: { I: '7' } }] as unknown as RowDto[]);
    const pending = new Map([['x:I', { value: '8' }]]);
    const key = (k: string): string => k;
    void key;
    const r = applyQuery(data, { filters: [{ col: 'I', op: 'ge', v: '7' }], sort: [] }, { pending });
    expect(r.order).toEqual(['x', 'y']);
  });

  it('countNonMatching: правлений рядок, що перестав відповідати, рахується', () => {
    const data = slice(rows());
    const q: TableQuery = { filters: [{ col: 'I', op: 'ge', v: '5' }], sort: [] };
    const shown = applyQuery(data, q).order;
    expect(countNonMatching(data, shown, q)).toBe(0);
    expect(countNonMatching(data, shown, q, { pending: new Map([['c:I', { value: '0' }]]) })).toBe(1);
  });

  it('distinctValues: значення з лічильниками, порожнє — під ключем пустого рядка', () => {
    const d = distinctValues(slice(makeRows(100, 2)), Columns[3]!);
    expect(d.reduce((sum, e) => sum + e.count, 0)).toBe(100);
  });
});

describe('tableQuery: text sorts by the reader\'s alphabet (locale)', () => {
  const data = (): TableSliceDto =>
    slice(['b', 'а', 'a', 'б'].map((v, i) => ({ rowKey: `r${i}`, rowKind: 'Item', cells: { S: v } }) as unknown as RowDto));
  const sorted = (locale: string): readonly string[] =>
    applyQuery(data(), { filters: [], sort: [{ col: 'S', dir: 'asc' }] }, { locale }).order;

  it('ru puts Cyrillic before Latin, en puts Latin first; kz is BCP 47 kk', () => {
    expect(sorted('ru')).toEqual(['r1', 'r3', 'r2', 'r0']);
    expect(sorted('en')).toEqual(['r2', 'r0', 'r1', 'r3']);
    expect(collatorFor('kz').resolvedOptions().locale).toBe('kk');
    expect(collatorFor('ru')).toBe(collatorFor('ru'));
  });
});

describe('nextSort', () => {
  it('без Shift: asc → desc → знято, один рівень', () => {
    expect(nextSort([], 'a', false)).toEqual([{ col: 'a', dir: 'asc' }]);
    expect(nextSort([{ col: 'a', dir: 'asc' }], 'a', false)).toEqual([{ col: 'a', dir: 'desc' }]);
    expect(nextSort([{ col: 'a', dir: 'desc' }], 'a', false)).toEqual([]);
    expect(nextSort([{ col: 'a', dir: 'asc' }], 'b', false)).toEqual([{ col: 'b', dir: 'asc' }]);
  });
  it('з Shift додає рівень', () => {
    expect(nextSort([{ col: 'a', dir: 'asc' }], 'b', true)).toEqual([{ col: 'a', dir: 'asc' }, { col: 'b', dir: 'asc' }]);
  });
});
