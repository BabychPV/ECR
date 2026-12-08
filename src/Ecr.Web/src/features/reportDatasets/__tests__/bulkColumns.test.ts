import { describe, expect, it } from 'vitest';
import { allChecked, applyCheck, checkedInOrder, NoChecked, pruneChecked, setChecked } from '../columnChecks';
import { moveColumns, removeColumn, removeColumns, specFromTable, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';

/** integ-rds-bulk-columns: чиста логіка масового вибору, видалення й переміщення колонок набору. */
const ref = { templateCode: 'T', sheetCode: 'S', tableCode: 'W', shape: 'Wide' as const };

function schemaOf(count: number): DatasetSourceSchema {
  return {
    viewName: 'tbl_W',
    exists: true,
    columns: Array.from({ length: count }, (_, i) => ({
      name: `C${String(i + 1).padStart(3, '0')}`,
      kind: 'Number' as const,
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    })),
  };
}

function specOf(count: number): DatasetSpec {
  return specFromTable('W', { en: 'W' }, null, ref, schemaOf(count));
}

const codes = (spec: DatasetSpec): string[] => spec.columns.map((column) => column.code);

describe('removeColumns', () => {
  it('прибирає колонки разом із відповідностями в усіх джерелах, решту не чіпає', () => {
    const spec = specOf(6);
    const next = removeColumns(spec, ['C002', 'C005']);

    expect(codes(next)).toEqual(['C001', 'C003', 'C004', 'C006']);
    expect(Object.keys(next.sources[0]?.map ?? {})).toEqual(['C001', 'C003', 'C004', 'C006']);
    expect(spec.columns).toHaveLength(6);
  });

  it('порівнює коди без регістру, як і одиночне видалення', () => {
    const next = removeColumns(specOf(3), ['c002']);

    expect(codes(next)).toEqual(['C001', 'C003']);
    expect(Object.keys(next.sources[0]?.map ?? {})).toEqual(['C001', 'C003']);
  });

  it('дає той самий опис, що й послідовні одиночні видалення', () => {
    const spec = specOf(40);
    const picked = ['C003', 'C017', 'C040', 'C001'];
    const oneByOne = picked.reduce(removeColumn, spec);

    expect(removeColumns(spec, picked)).toEqual(oneByOne);
  });

  it('нічого не вибрано чи кодів немає в описі — те саме посилання, без нової копії', () => {
    const spec = specOf(4);

    expect(removeColumns(spec, [])).toBe(spec);
    expect(removeColumns(spec, ['Nope'])).toBe(spec);
  });

  it('джерело без відповідностей прибраних колонок лишається тим самим обʼєктом', () => {
    const spec = specOf(4);
    const withOther = { ...spec, sources: [...spec.sources, { ...spec.sources[0]!, map: { C001: { kind: 'Column' as const, column: 'C001' } } }] };
    const next = removeColumns(withOther, ['C004']);

    expect(next.sources[1]).toBe(withOther.sources[1]);
    expect(next.sources[0]).not.toBe(withOther.sources[0]);
  });
});

describe('moveColumns', () => {
  const spec = specOf(6);

  it('«вгору» зсуває вибране на одне місце, зберігаючи порядок решти', () => {
    expect(codes(moveColumns(spec, ['C003', 'C005'], 'up'))).toEqual(['C001', 'C003', 'C002', 'C005', 'C004', 'C006']);
  });

  it('«вниз» зсуває вибране на одне місце', () => {
    expect(codes(moveColumns(spec, ['C002', 'C004'], 'down'))).toEqual(['C001', 'C003', 'C002', 'C005', 'C004', 'C006']);
  });

  it('блок, що вже впирається в край, стоїть на місці, решта вибраних рухається', () => {
    expect(codes(moveColumns(spec, ['C001', 'C002', 'C004'], 'up'))).toEqual(['C001', 'C002', 'C004', 'C003', 'C005', 'C006']);
    expect(codes(moveColumns(spec, ['C005', 'C006'], 'down'))).toEqual(codes(spec));
  });

  it('«на початок» і «в кінець» збирають вибране разом у взаємному порядку', () => {
    expect(codes(moveColumns(spec, ['C005', 'C002'], 'start'))).toEqual(['C002', 'C005', 'C001', 'C003', 'C004', 'C006']);
    expect(codes(moveColumns(spec, ['C005', 'C002'], 'end'))).toEqual(['C001', 'C003', 'C004', 'C006', 'C002', 'C005']);
  });

  it('нічого не змінилося — те саме посилання; відповідності не чіпаються', () => {
    expect(moveColumns(spec, ['C001'], 'start')).toBe(spec);
    expect(moveColumns(spec, [], 'up')).toBe(spec);
    expect(moveColumns(spec, ['C004'], 'down').sources).toBe(spec.sources);
  });
});

describe('вибір колонок прапорцями', () => {
  const columns = specOf(10).columns;

  it('один прапорець ставиться й знімається; зайвий виклик не плодить копій', () => {
    const one = setChecked(NoChecked, 'C003', true);

    expect([...one]).toEqual(['C003']);
    expect(setChecked(one, 'C003', true)).toBe(one);
    expect(setChecked(one, 'C003', false).size).toBe(0);
    expect(NoChecked.size).toBe(0);
  });

  it('Shift + клік ставить діапазон між попереднім і цим клікнутим в обидва боки', () => {
    const forward = applyCheck(NoChecked, columns, 'C002', 'C005', true, true);
    const backward = applyCheck(NoChecked, columns, 'C008', 'C006', true, true);

    expect(checkedInOrder(forward, columns)).toEqual(['C002', 'C003', 'C004', 'C005']);
    expect(checkedInOrder(backward, columns)).toEqual(['C006', 'C007', 'C008']);
  });

  it('Shift + клік на знятому прапорці знімає діапазон, а без Shift чи без опори — лише один', () => {
    const all = allChecked(columns);

    expect(checkedInOrder(applyCheck(all, columns, 'C002', 'C004', false, true), columns)).toHaveLength(7);
    expect([...applyCheck(NoChecked, columns, 'C002', 'C005', true, false)]).toEqual(['C005']);
    expect([...applyCheck(NoChecked, columns, null, 'C005', true, true)]).toEqual(['C005']);
  });

  it('«вибрати всі» бере кожну колонку, а прибрані з опису колонки з вибору випадають', () => {
    const all = allChecked(columns);
    const fewer = columns.filter((column) => column.code !== 'C004');

    expect(all.size).toBe(10);
    expect(pruneChecked(all, fewer).size).toBe(9);
    expect(pruneChecked(all, columns)).toBe(all);
    expect(pruneChecked(NoChecked, columns)).toBe(NoChecked);
  });

  it('вибрані коди віддаються в порядку переліку, а не в порядку кліків', () => {
    const picked = setChecked(setChecked(NoChecked, 'C009', true), 'C002', true);

    expect(checkedInOrder(picked, columns)).toEqual(['C002', 'C009']);
  });
});
