import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { TableStatus } from '@/features/documents/api';
import {
  buildTableTree,
  fillStateOf,
  resolveTable,
  tableNumber,
  tableUrlKey,
  withIssueCounts,
} from '../tableTreeModel';
import { filterTableTree, sheetProgress } from '../tableTreeFilter';

/**
 * Table tree model (`UI-22`): table state, filter, key in the address.
 *
 * ⛔ The most expensive mistake here is to show a state we do not know: "empty" about a table with no
 * status and "filled" about a table where there is nothing for a person to fill (`R-13`, `A7-28`).
 */
function table(ordinal: number, code = `T${String(ordinal)}`, instance = 100 + ordinal, def = ordinal): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: code,
    tableDefId: def,
    tableInstanceId: instance,
    tableNameL10n: { values: { en: `Table ${String(ordinal)}` } },
    tableOrdinal: ordinal,
  };
}

function status(def: number, filled: number, input: number, errors: number | null = null, warnings: number | null = null): TableStatus {
  return { tableDefId: def, sheetCode: 'S1', filledCells: filled, inputCells: input, errorCount: errors, warningCount: warnings, isClosed: false, rowCount: 0 };
}

describe('fillStateOf', () => {
  it.each([
    ['без статусу — невідомо', undefined, 'unknown'],
    ['нічого заповнювати — не «заповнена» (R-13)', status(1, 0, 0), 'none'],
    ['жодної комірки', status(1, 0, 10), 'empty'],
    ['частина', status(1, 3, 10), 'partial'],
    ['усе', status(1, 10, 10), 'filled'],
    ['помилка важить більше за заповненість', status(1, 10, 10, 2), 'error'],
    ['нуль помилок — не помилка', status(1, 10, 10, 0, 3), 'filled'],
  ] as const)('%s', (_name, given, expected) => {
    expect(fillStateOf(given)).toBe(expected);
  });
});

describe('withIssueCounts (F361): the tree counts as Issues does', () => {
  const raw = [status(1, 5, 5, 2, 0), status(2, 5, 5, 0, 0)];

  it('the numbers of the model replace the raw ones, with the state of the table', () => {
    const items = buildTableTree([table(1), table(2)], withIssueCounts(raw, [table(1), table(2)], { '101': { errors: 0, warnings: 0 }, '102': { errors: 1, warnings: 1 } }));

    expect(items.map(({ state, errors, warnings }) => [state, errors, warnings])).toEqual([['filled', 0, 0], ['error', 1, 1]]);
  });

  it('without the model, or for a table it does not know, the raw numbers stay', () => {
    expect(withIssueCounts(raw, [table(1)], undefined)).toBe(raw);
    expect(withIssueCounts(raw, [table(1)], { '101': { errors: 1, warnings: 0 } })?.map((row) => row.errorCount)).toEqual([1, 0]);
    expect(withIssueCounts(undefined, [table(1)], {})).toBeUndefined();
  });
});

describe('buildTableTree', () => {
  it('упорядковує за tableOrdinal і зіставляє статус за tableDefId', () => {
    const items = buildTableTree([table(2), table(1)], [status(1, 5, 5), status(2, 1, 5, 4, 1)]);

    expect(items.map((item) => item.table.tableOrdinal)).toEqual([1, 2]);
    expect(items.map((item) => item.state)).toEqual(['filled', 'error']);
    expect(items[1]).toMatchObject({ errors: 4, warnings: 1, filledCells: 1, inputCells: 5 });
  });

  it('статус ще не прийшов — усі невідомі, лічильників немає', () => {
    const items = buildTableTree([table(1)], undefined);

    expect(items[0]).toMatchObject({ state: 'unknown', errors: null, warnings: null });
  });
});

describe('filterTableTree', () => {
  const items = buildTableTree(
    [table(1, 'AIR'), table(2, 'WATER'), table(3, 'WASTE')],
    [status(1, 0, 1), status(2, 0, 1, 1), status(3, 0, 1)],
  );
  const name = (t: DocumentTableDto): string => t.tableNameL10n.values?.['en'] ?? '';

  it('шукає в назві, коді й номері без урахування регістру', () => {
    expect(filterTableTree(items, { query: 'wa', errorsOnly: false }, name).map((i) => i.table.tableCode)).toEqual(['WATER', 'WASTE']);
    expect(filterTableTree(items, { query: 'table 3', errorsOnly: false }, name).map((i) => i.table.tableCode)).toEqual(['WASTE']);
    expect(filterTableTree(items, { query: ' 1 ', errorsOnly: false }, name).map((i) => i.table.tableCode)).toEqual(['AIR']);
  });

  it('«лише з помилками»', () => {
    expect(filterTableTree(items, { query: '', errorsOnly: true }, name).map((i) => i.table.tableCode)).toEqual(['WATER']);
  });

  it('«лише з помилками»: помилка перевірки АБО проблема розрахунку; без позначки - ні', () => {
    const counts = new Map([['AIR', 2], ['WASTE', 0]]);

    expect(filterTableTree(items, { query: '', errorsOnly: true }, name, counts).map((i) => i.table.tableCode)).toEqual(['AIR', 'WATER']);
    expect(filterTableTree(items, { query: 'waste', errorsOnly: true }, name, counts)).toEqual([]);
  });
});

describe('sheetProgress', () => {
  it('рахує лише таблиці, де людині є що заповнити (R-13)', () => {
    const items = buildTableTree(
      [table(1), table(2), table(3)],
      [status(1, 5, 5), status(2, 0, 0, null, 2), status(3, 1, 5, 3)],
    );

    expect(sheetProgress(items)).toEqual({ filled: 1, total: 2, errors: 3, warnings: 2 });
  });
});

describe('прихований аркуш і вузька роль', () => {
  it('статус чужого аркуша з тим самим tableDefId не підміняє статус таблиці', () => {
    const items = buildTableTree([table(1)], [
      { ...status(1, 9, 9, 7, 4), sheetCode: 'HIDDEN' },
      status(1, 1, 5, null, null),
    ]);

    expect(items[0]).toMatchObject({ state: 'partial', errors: null, warnings: null });
  });

  it('лічильники null по всьому аркушу — у підсумку null, не 0', () => {
    const items = buildTableTree([table(1), table(2)], [status(1, 5, 5), status(2, 0, 5)]);

    expect(sheetProgress(items)).toEqual({ filled: 1, total: 2, errors: null, warnings: null });
  });
});

describe('ключ таблиці в адресі', () => {
  it('код таблиці; повтор коду — екземпляр, і обидва ключі відновлюють вибір', () => {
    const tables = [table(1, 'A'), table(2, 'B', 202), table(3, 'B', 203)];

    expect(tableUrlKey(tables[0]!, tables)).toBe('A');
    expect(tableUrlKey(tables[2]!, tables)).toBe('#203');
    expect(resolveTable('A', tables)?.tableInstanceId).toBe(101);
    expect(resolveTable('#203', tables)?.tableInstanceId).toBe(203);
  });

  it('TC02: КОД#sheetCopyId відновлює таблицю саме цієї копії аркуша, а голий код - будь-яку', () => {
    const original = table(1, 'A', 101);
    const copy = { ...table(2, 'A', 301), sheetCopyId: 77 } as DocumentTableDto;
    const tables = [original, copy];

    expect(resolveTable('A#77', tables)?.tableInstanceId).toBe(301);
    expect(resolveTable('A', tables)?.tableInstanceId).toBe(101);
    expect(resolveTable('A#78', tables)?.tableInstanceId).toBe(101);
  });

  it('без ключа або з чужим ключем — перша таблиця за порядком шаблону', () => {
    const tables = [table(2), table(1)];

    expect(resolveTable(null, tables)?.tableOrdinal).toBe(1);
    expect(resolveTable('NOPE', tables)?.tableOrdinal).toBe(1);
    expect(resolveTable(null, [])).toBeUndefined();
  });
});

/*
 * ✎ integ-sheet-open-table AC-2 (human 29.11, doc 96 Dust: T6_01…T6_10 have 0 rows, T6_11/T6_12 one row each; the sheet
 * opened on the empty 6.01). Without the fix these are red: without a key it is always `ordered[0]`.
 */
describe('вибір таблиці аркуша без адреси: пам\'ять > проблеми > дані > перша', () => {
  // Dust: 6.01, 6.02, 6.05 (dynamic, 0 rows), 6.11 (row, data), 6.12 (row, data + problems).
  const dust = [table(1, 'T6_01'), table(2, 'T6_02'), table(3, 'T6_05'), table(4, 'T6_11'), table(5, 'T6_12')];
  const statuses = [status(1, 0, 0), status(2, 0, 0), status(3, 0, 0), status(4, 3, 8), status(5, 2, 8)];

  it('дані є лише в 6.11/6.12, проблем немає — перша з даними (6.11)', () => {
    expect(resolveTable(null, dust, { statuses })?.tableCode).toBe('T6_11');
  });

  it('у 6.12 проблеми розрахунку — вона, а не перша з даними', () => {
    expect(resolveTable(null, dust, { statuses, issueCounts: new Map([['T6_12', 10]]) })?.tableCode).toBe('T6_12');
  });

  it('помилки перевірки (tables/status) — теж «проблеми»', () => {
    expect(resolveTable(null, dust, { statuses: [...statuses.slice(0, 4), status(5, 2, 8, 1)] })?.tableCode).toBe('T6_12');
  });

  it('остання переглянута таблиця аркуша важить більше за проблеми; застаріла пам\'ять — наступне правило', () => {
    const hints = { statuses, issueCounts: new Map([['T6_12', 10]]) };
    expect(resolveTable(null, dust, { ...hints, remembered: 'T6_02' })?.tableCode).toBe('T6_02');
    expect(resolveTable(null, dust, { ...hints, remembered: 'GONE' })?.tableCode).toBe('T6_12');
  });

  it('явна адреса (?table=, Go to, посилання з чату TC02) — понад усе', () => {
    const hints = { statuses, issueCounts: new Map([['T6_12', 10]]), remembered: 'T6_02' };
    expect(resolveTable('T6_05', dust, hints)?.tableCode).toBe('T6_05');
    expect(resolveTable('#101', dust, hints)?.tableCode).toBe('T6_01');
  });

  it('статусів ще немає, проблем немає — перша за порядком (як доти)', () => {
    expect(resolveTable(null, dust, {})?.tableCode).toBe('T6_01');
    expect(resolveTable(null, dust, { statuses: undefined, issueCounts: new Map() })?.tableCode).toBe('T6_01');
  });
});

describe('номер таблиці для людини (звірка batch-4 з макетом, п.8b)', () => {
  it('рахує з одиниці в порядку шаблону, а не сирий tableOrdinal з нуля чи з пропусками', () => {
    const tables = [table(7), table(0), table(3)];

    expect(tables.map((item) => tableNumber(item, tables))).toEqual([3, 1, 2]);
  });

  it('пошук у дереві — за тим самим номером', () => {
    const items = buildTableTree([table(0, 'AAA'), table(4, 'BBB')], undefined);
    const shown = filterTableTree(items, { query: '2', errorsOnly: false }, () => 'x');

    expect(shown.map((item) => item.table.tableCode)).toEqual(['BBB']);
  });
});
