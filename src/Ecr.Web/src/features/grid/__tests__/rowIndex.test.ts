import { describe, expect, it } from 'vitest';
import type { ColumnDto, RegistryEntryDto, RowDto, TableSliceDto } from '@/api/types';
import { columnIndexOf, rowIndexOf } from '../rowIndex';
import { valueOf } from '../edits';
import { lookupCellDisplay } from '../LookupCellEditor';

/**
 * `CL-03` (`DIRECTIVE-14-ARCH.md` §3.5): no linear
 * search in hot callbacks.
 *
 * ⛔ **The proof is an ACCESS COUNTER on the array, not time.** And this is the third revision
 * of this test; the two previous ones failed, both NOT on a defect:
 *
 * 1. `elapsed < 50 ms` — an absolute threshold. It failed at once (64.7 ms), because on the machine
 *       other runs were going in parallel: it measured runner load.
 * 2. `indexed * 5 < linear` — a ratio. It looked machine-independent and also
 *       failed at the gate: 78.7 vs 76.5, i.e. **4.86× instead of 5×**. A ratio
 *       is free of machine speed, but not of its SCHEDULER: if the process was preempted between two
 *       measurements, the factor drifts.
 *
 * The subject of this plan line is "there is no linear search in a hot callback", and
 * this assertion is **counted, not timed**: the array is wrapped in a
 * `Proxy` that counts index accesses. A linear `find` touches
 * ~N/2 elements **per** lookup; the index walks the array **once** and then
 * does not touch it at all. The numbers differ by three orders of magnitude and depend neither
 * on the machine, nor the scheduler, nor the JIT.
 *
 * ⚠ The volume stayed realistic: 30 000 cells (a 500×60 paste, the standard size
 * from `ФВ-9.16`) × 500 rows = up to 15 million comparisons in a synchronous `onPaste`.
 */

/** An array that counts index accesses. */
function counting<T>(items: readonly T[]): { readonly items: readonly T[]; readonly reads: () => number } {
  let reads = 0;

  const proxy = new Proxy(items, {
    get(target, property, receiver): unknown {
      // ⚠ We count ONLY access BY INDEX. `length`, `find`, the iterator and other
      // properties are not element accesses, and counting them would mean
      // comparing different things in the two branches.
      if (typeof property === 'string' && /^\d+$/.test(property)) reads += 1;

      return Reflect.get(target, property, receiver);
    },
  }) as readonly T[];

  return { items: proxy, reads: () => reads };
}

const RowCount = 500;
const ColumnCount = 60;

/**
 * How many lookups the CONTROL (linear) loop makes.
 *
 * ⚠ Not 30 000: every access through a `Proxy` costs a trap, and a linear search
 * at full volume would give millions of traps — the test would not fit the timeout (this
 * literally happened, 5 s). The contrast "N/2 per lookup" vs "N once"
 * is visible already at two hundred, while the indexed branch is still run over
 * the full 30 000.
 */
const ControlSample = 200;

function bigSlice(): TableSliceDto {
  const columns: ColumnDto[] = Array.from({ length: ColumnCount }, (_, index) => ({
    id: index + 1,
    code: `C${String(index + 1)}`,
    header: `Колонка ${String(index + 1)}`,
    dataType: 'Decimal',
    ordinal: index + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
  })) as ColumnDto[];

  const rows: RowDto[] = Array.from({ length: RowCount }, (_, index) => {
    const cells: Record<string, unknown> = {};
    for (const column of columns) cells[column.code] = index;

    return {
      rowKey: `R${String(index + 1)}`,
      ordinal: index + 1,
      rowKind: 'Static',
      label: null,
      rowVersion: '0x01',
      cells,
      isOrphaned: false,
    };
  }) as RowDto[];

  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns,
    rows,
    cellPermissions: {},
    cellConfirmations: {},
  } as TableSliceDto;
}

/** Row by position; throws instead of returning `undefined` (`noUncheckedIndexedAccess`). */
function rowAt(slice: TableSliceDto, index: number): RowDto {
  const row = slice.rows[index];
  if (row === undefined) throw new Error(`у зрізі немає рядка ${String(index)}`);

  return row;
}

describe('CL-03 · знімок undo для вставки', () => {
  /**
   * The index walks the row array **once**, the linear search — on every
   * lookup. We count accesses, not time (why exactly so — see the file header).
   */
  it('індексований пошук торкається масиву один раз, лінійний — на кожен запит', () => {
    const slice = bigSlice();

    const edits = slice.rows.flatMap((row) =>
      slice.columns.map((column) => ({ rowKey: row.rowKey, columnCode: column.code })),
    );

    expect(edits).toHaveLength(RowCount * ColumnCount);

    // ⚠ The control uses a SAMPLE, not the full volume: every access through a
    // `Proxy` costs a trap, and a linear search over all 30 000 lookups would give
    // ~7 million traps — the test would not fit the timeout. The assertion does not
    // weaken from this: the contrast between "N/2 per lookup" and "N once" is visible already at
    // two hundred.
    // ⛔ A sample with a STEP, not the first N. The first revision took `slice(0, 200)` —
    // and `edits` are built row by row, so all two hundred fell into the first
    // four rows, and the linear `find` found them at the very first element: 940
    // accesses instead of the expected tens of thousands. The test showed this, and this is
    // exactly what the counter was introduced for: it catches an error in the MEASUREMENT
    // that a stopwatch would not see at all.
    const stride = Math.max(1, Math.floor(edits.length / ControlSample));
    const sample = edits.filter((_, index) => index % stride === 0).slice(0, ControlSample);

    const control = counting(slice.rows);
    const controlSlice = { ...slice, rows: control.items } as TableSliceDto;

    let linearSum = 0;
    for (const edit of sample) {
      const row = control.items.find((candidate) => candidate.rowKey === edit.rowKey);
      linearSum += Number(row?.cells[edit.columnCode] ?? 0);
    }

    // ⚠ Results are compared on the SAME sample, otherwise "fewer accesses"
    // can be obtained simply by finding nothing.
    let sampleSum = 0;
    for (const edit of sample) {
      sampleSum += Number(valueOf(controlSlice, edit.rowKey, edit.columnCode));
    }

    expect(sampleSum).toBeGreaterThan(0);
    expect(linearSum).toBe(sampleSum);

    // ⛔ The main assertion is on the FULL volume: the index is built once,
    // so there are exactly as many accesses as rows, however many lookups there are.
    // Not "fewer than the control" — an exact number that drifts neither with the machine,
    // nor the scheduler, nor the JIT.
    const indexed = counting(slice.rows);
    const indexedSlice = { ...slice, rows: indexed.items } as TableSliceDto;

    let sum = 0;
    for (const edit of edits) {
      sum += Number(valueOf(indexedSlice, edit.rowKey, edit.columnCode));
    }

    expect(sum).toBeGreaterThan(0);
    expect(indexed.reads()).toBe(RowCount);

    // And the control on two hundred lookups already touched the array two orders of magnitude
    // more than the index on thirty thousand.
    expect(control.reads()).toBeGreaterThan(RowCount * 20);
  });
});

describe('CL-03 · мапа рядків і колонок', () => {
  it('мемоїзована за самим масивом рядків, а не за зрізом', () => {
    const slice = bigSlice();

    expect(rowIndexOf(slice)).toBe(rowIndexOf(slice));

    // A new wrapper object with the SAME rows — the same map.
    expect(rowIndexOf({ ...slice })).toBe(rowIndexOf(slice));

    // New rows — a new map: otherwise after saving the grid would show
    // old values.
    const patched = { ...slice, rows: [...slice.rows] };
    expect(rowIndexOf(patched)).not.toBe(rowIndexOf(slice));
    expect(rowIndexOf(patched).get('R1')).toBe(rowAt(slice, 0));
  });

  it('дублікат ключа: виграє перший — та сама поведінка, що й у find()', () => {
    const slice = bigSlice();
    const first = rowAt(slice, 0);
    const twin: RowDto = { ...first, rowVersion: '0xFF' };
    const withTwin = { ...slice, rows: [...slice.rows, twin] };

    expect(rowIndexOf(withTwin).get('R1')).toBe(first);
    expect(columnIndexOf(slice).get('C7')).toBe(slice.columns[6]);
  });

  it('невідомий ключ — undefined, а не чужий рядок', () => {
    expect(rowIndexOf(bigSlice()).get('R0')).toBeUndefined();
    expect(valueOf(bigSlice(), 'R0', 'C1')).toBeNull();
  });
});

describe('CL-03 · показ Lookup-комірки', () => {
  const entries = Array.from(
    { length: 5000 },
    (_, index) => ({ id: index + 1, display: `Запис ${String(index + 1)}` }) as RegistryEntryDto,
  );

  it('останній запис довідника знаходиться так само, як і перший', () => {
    expect(lookupCellDisplay(5000, entries)).toBe('Запис 5000');
    expect(lookupCellDisplay('1', entries)).toBe('Запис 1');
  });

  it('невідомий запис лишається видимим ідентифікатором, а не порожньою коміркою', () => {
    expect(lookupCellDisplay(90_001, entries)).toBe('90001');
    expect(lookupCellDisplay(null, entries)).toBe('');
  });

  /**
   * ⛔ The same access counter as above, and for the same reason: time here
   * would measure the runner. The control is `entries.find` per cell, i.e. exactly
   * what `CL-03` removed.
   */
  it('мапа записів будується один раз, лінійний пошук — на кожну комірку', () => {
    const cells = RowCount * ColumnCount;

    // The control is a sample, for the same reason as above: `Proxy` traps on
    // 30 000 × ~2500 accesses would not fit the timeout.
    // ⚠ Identifiers are taken with a STEP across the whole registry, not consecutively: 1…200
    // lie at the start of the array, and a linear search would find them at once — the control
    // would measure luck with the order, not linearity.
    const step = Math.max(1, Math.floor(entries.length / ControlSample));

    const control = counting(entries);
    let linearShown = 0;
    let sampleShown = 0;
    for (let cell = 0; cell < ControlSample; cell += 1) {
      const id = ((cell * step) % entries.length) + 1;
      const entry = control.items.find((candidate) => candidate.id === id);
      linearShown += (entry?.display ?? String(id)).length;
      sampleShown += lookupCellDisplay(id, control.items).length;
    }

    expect(sampleShown).toBeGreaterThan(0);
    expect(linearShown).toBe(sampleShown);

    const indexed = counting(entries);
    let shown = 0;
    for (let cell = 0; cell < cells; cell += 1) {
      shown += lookupCellDisplay((cell % 5000) + 1, indexed.items).length;
    }

    expect(shown).toBeGreaterThan(0);
    expect(indexed.reads()).toBe(entries.length);
    expect(control.reads()).toBeGreaterThan(entries.length * 20);
  });
});
