import { describe, expect, it } from 'vitest';
import {
  assembleCompletionBase,
  functionInfo,
  inputTablesFor,
  inputTablesFromDtos,
  liveTemplateVersionId,
  namedTemplateCodes,
  scriptTableCodes,
  templatesToRead,
  type ScriptTemplateSource,
} from '../scriptInputTables';
import { scriptCompletions } from '../scriptCompletion';
import { outline, outlineTable } from './fixtures';

function source(templateCode: string, tables: Record<string, string[]>): ScriptTemplateSource {
  return {
    templateCode,
    structure: {
      sheets: [
        {
          tables: Object.entries(tables).map(([code, columns]) => ({
            code,
            columns: columns.map((column) => ({
              code: column,
              dataType: 'Decimal',
              headerL10n: { values: { en: `H ${column}` } },
            })),
          })),
        },
      ],
    } as never,
  };
}

const templates = [
  { id: 1, code: 'HSE', isArchived: false },
  { id: 2, code: 'OTHER', isArchived: false },
  { id: 3, code: 'OLD', isArchived: true },
];

describe('контекст підказок із наявних API', () => {
  it('структури читаються лише коли скрипт назвав таблиці; названий шаблон звужує вибір', () => {
    expect(templatesToRead(outline(), templates)).toEqual([]);
    expect(templatesToRead(null, templates)).toEqual([]);

    const anonymous = outline({ tables: [outlineTable('T')] });
    expect(templatesToRead(anonymous, templates).map((t) => t.code)).toEqual(['HSE', 'OTHER']);

    const named = outline({ tables: [outlineTable('T', null, 'OTHER')] });
    expect(templatesToRead(named, templates).map((t) => t.code)).toEqual(['OTHER']);

    // An unknown template code does not leave the editor without columns: all non-archived ones are taken.
    const unknown = outline({ tables: [outlineTable('T', null, 'NOPE')] });
    expect(templatesToRead(unknown, templates)).toHaveLength(2);
    expect(namedTemplateCodes(named)).toEqual(['OTHER']);
  });

  it('чинна версія шаблону — опублікована з найбільшим Id', () => {
    expect(liveTemplateVersionId([])).toBeNull();
    expect(liveTemplateVersionId([{ id: 9, status: 'Draft' }])).toBeNull();
    expect(
      liveTemplateVersionId([
        { id: 3, status: 'Published' },
        { id: 7, status: 'Published' },
        { id: 9, status: 'Draft' },
        { id: 11, status: 'Deprecated' },
      ]),
    ).toBe(7);
  });

  it('колонки беруться для таблиць зі скрипта; шаблон із outline має перевагу', () => {
    const sources = [source('HSE', { T1: ['A', 'B'] }), source('OTHER', { T1: ['X'], T2: ['Y'] })];

    const tables = inputTablesFor(
      outline({ tables: [outlineTable('T1'), outlineTable('T2', 'Alias'), outlineTable('NONE')] }),
      sources,
    );
    expect(tables.map((t) => [t.tableCode, t.columns.map((c) => c.code)])).toEqual([
      ['T1', ['A', 'B']],
      ['T2', ['Y']],
    ]);
    expect(tables[0]?.columns[0]).toMatchObject({ dataType: 'Decimal' });

    const pinned = inputTablesFor(outline({ tables: [outlineTable('T1', null, 'OTHER')] }), sources);
    expect(pinned[0]?.columns.map((c) => c.code)).toEqual(['X']);
  });

  it('months-by-data: months come from the template structure, not from the end of the code', () => {
    const column = (code: string, month: number | null) => ({
      code,
      dataType: 'Decimal',
      isMonthColumn: month !== null,
      monthNumber: month,
      headerL10n: { values: { en: code } },
    });
    const structure = {
      sheets: [{ tables: [{ code: 'T1', columns: [column('Volume_M01', 1), column('JanFlow', 1), column('Rate_M05', null)] }] }],
    } as never;
    const base = assembleCompletionBase({
      outline: outline({ tables: [outlineTable('T1')] }),
      sources: [{ templateCode: 'HSE', structure }],
      functions: [],
      headerFields: [],
    });

    expect(base.tables[0]?.columns.map((c) => [c.code, c.isMonthColumn, c.monthNumber])).toEqual([
      ['Volume_M01', true, 1],
      ['JanFlow', true, 1],
      ['Rate_M05', false, null],
    ]);
    expect(scriptCompletions({ ...base, text: 'var x = row.', offset: 12 }).map((i) => i.insertText)).toEqual([
      // The template structure does not tell the name: the column is offered by its own code.
      'Volume_M01',
      'JanFlow',
      'Rate_M05',
    ]);
  });

  it('підпис вбудованої функції показує арність і тип результату', () => {
    expect(functionInfo({ name: 'Sum', resultType: 'Number', minArgs: 1, maxArgs: null }).signature).toBe('Sum(1…) → Number');
    expect(functionInfo({ name: 'Round', resultType: 'Number', minArgs: 1, maxArgs: 2 }).signature).toBe('Round(1…2) → Number');
    expect(functionInfo({ name: 'Now', resultType: null, minArgs: 0, maxArgs: 0 }).signature).toBe('Now(0)');
  });

  it('зібраний контекст дає підказки колонок після row. і функції на верхньому рівні', () => {
    const o = outline({ tables: [outlineTable('T1')] });
    const base = assembleCompletionBase({
      outline: o,
      sources: [source('HSE', { T1: ['Land_Fuel'] })],
      functions: [{ name: 'Round', resultType: 'Number', minArgs: 1, maxArgs: 2 }],
      headerFields: ['Company'],
    });

    const afterRow = scriptCompletions({ ...base, text: 'var x = row.', offset: 12 });
    expect(afterRow.map((i) => i.label)).toEqual(['Land_Fuel']);

    const top = scriptCompletions({ ...base, text: 'var x = ', offset: 8 });
    expect(top.find((i) => i.label === 'Round')?.detail).toBe('Round(1…2) → Number');

    const header = scriptCompletions({ ...base, text: 'var x = header.', offset: 15 });
    expect(header.map((i) => i.label)).toEqual(['Company']);
  });
});

describe('колонки з script/tables', () => {
  const dtos = [
    {
      requested: 'HSE.Fuel',
      templateCode: 'HSE',
      tableCode: 'Fuel',
      columns: [
        { code: 'Hours', dataType: 'Decimal', isMonthColumn: false, monthNumber: null, unitCode: 'h', monthName: null },
        { code: 'Jan', dataType: 'Decimal', isMonthColumn: true, monthNumber: 1, unitCode: null, monthName: null },
      ],
      monthAliases: [],
    },
  ];

  it('коди запиту: Шаблон.Таблиця, якщо шаблон названо; без повторів', () => {
    const o = outline({
      tables: [outlineTable('Fuel', null, 'HSE'), outlineTable('Stream'), outlineTable('Fuel', 'F2', 'HSE')],
    });
    expect(scriptTableCodes(o)).toEqual(['HSE.Fuel', 'Stream']);
    expect(scriptTableCodes(null)).toEqual([]);
  });

  it('відповідь → таблиці підказок із місячними колонками', () => {
    expect(inputTablesFromDtos(dtos)).toEqual([
      {
        tableCode: 'Fuel',
        columns: [
          { code: 'Hours', header: null, dataType: 'Decimal', isMonthColumn: false, monthNumber: null, monthName: null },
          { code: 'Jan', header: null, dataType: 'Decimal', isMonthColumn: true, monthNumber: 1, monthName: null },
        ],
        monthAliases: [],
      },
    ]);
  });

  it('F13c: код таблиці в кількох шаблонах — колонки й псевдоніми місяців об’єднуються, а не береться перший', () => {
    const column = (code: string, isMonthColumn = false) => ({
      code, dataType: 'Decimal', isMonthColumn, monthNumber: null, unitCode: null, monthName: null,
    });
    const merged = inputTablesFromDtos([
      { requested: 'Fuel', templateCode: 'HSE', tableCode: 'Fuel', columns: [column('Hours'), column('A')], monthAliases: ['Run'] },
      { requested: 'Fuel', templateCode: 'ECO', tableCode: 'Fuel', columns: [column('Hours', true), column('B')], monthAliases: ['Run', 'Idle'] },
      { requested: 'Stream', templateCode: 'ECO', tableCode: 'Stream', columns: [column('S')], monthAliases: [] },
    ]);
    expect(merged.map((t) => t.tableCode)).toEqual(['Fuel', 'Stream']);
    expect(merged[0]?.columns.map((c) => c.code)).toEqual(['Hours', 'A', 'B']);
    expect(merged[0]?.columns[0]?.isMonthColumn).toBe(true);
    expect(merged[0]?.monthAliases).toEqual(['Run', 'Idle']);
  });

  it('F13c: подсказки `row.` містять колонки всіх шаблонів і псевдоніми місяців як `Alias[m]`', () => {
    const column = (code: string) => ({ code, dataType: 'Decimal', isMonthColumn: false, monthNumber: null, unitCode: null, monthName: null });
    const liveTables = inputTablesFromDtos([
      { requested: 'Fuel', templateCode: 'HSE', tableCode: 'Fuel', columns: [column('A')], monthAliases: ['Run'] },
      { requested: 'Fuel', templateCode: 'ECO', tableCode: 'Fuel', columns: [column('B')], monthAliases: [] },
    ]);
    const o = outline({ tables: [outlineTable('Fuel')] });
    const base = assembleCompletionBase({ outline: o, sources: [], functions: [], headerFields: [], liveTables });
    const text = 'rows from Fuel where row.';
    const items = scriptCompletions({
      text, offset: text.length, outline: base.outline, tables: base.tables, functions: [], headerFields: [],
    });
    expect(items.map((i) => i.label).sort()).toEqual(['A', 'B', 'Run']);
    const run = items.find((i) => i.label === 'Run');
    expect(run?.isSnippet).toBe(true);
    expect(run?.insertText).toContain('Run[');

    const aliased = 'table F = Fuel; var x = Sum(F.';
    const viaAlias = scriptCompletions({
      text: aliased, offset: aliased.length, outline: base.outline, tables: base.tables, functions: [], headerFields: [],
    });
    expect(viaAlias.map((i) => i.label).sort()).toEqual(['A', 'B', 'Run']);
  });

  it('assembleCompletionBase: живі таблиці мають перевагу, порожні — запасний шлях зі структур', () => {
    const o = outline({ tables: [outlineTable('Fuel')] });
    const sources = [source('HSE', { Fuel: ['FromStructure'] })];
    const live = assembleCompletionBase({
      outline: o, sources, functions: [], headerFields: [], liveTables: inputTablesFromDtos(dtos),
    });
    expect(live.tables[0]?.columns.map((c) => c.code)).toEqual(['Hours', 'Jan']);

    const fallback = assembleCompletionBase({
      outline: o, sources, functions: [], headerFields: [], liveTables: [],
    });
    expect(fallback.tables[0]?.columns.map((c) => c.code)).toEqual(['FromStructure']);
  });

  it('F13: запит не має більше за ліміт сервера (50 кодів)', () => {
    const many = outline({
      tables: Array.from({ length: 60 }, (_, i) => outlineTable(`T${String(i)}`)),
    });
    const codes = scriptTableCodes(many);
    expect(codes).toHaveLength(50);
    expect(codes[0]).toBe('T0');
    expect(codes[49]).toBe('T49');
  });
});
