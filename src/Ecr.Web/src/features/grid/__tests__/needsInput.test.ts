import { describe, expect, it } from 'vitest';
import type { RequiredInputCell } from '@/api/client';
import { markedMonthColumns } from '../monthColumnStatus';
import { needsInputByColumn, needsInputCells, needsInputHint, needsInputInfoCells, needsInputInfoMap, needsInputMaps, type NeedsInputSources } from '../needsInput';

/**
 * ✎ DOCUX L2 (§4.1 of the plan): the "a value is needed here" model - the `isRequired` template right on open, methodology inputs
 * (`ECR-CALC-0437`), "Missing input" from the issues list; from current values; Q4 - spare empty rows without marks.
 */
const Columns = [
  { code: 'NAME', isRequired: true },
  { code: 'FUEL', isRequired: false },
  { code: 'QTY', isRequired: false },
];

function sources(over: Partial<NeedsInputSources> = {}): NeedsInputSources {
  return {
    columns: Columns,
    rows: [
      { rowKey: 'fixed', rowKind: 'Item' },
      { rowKey: 'spare', rowKind: 'Dynamic' },
      { rowKey: 'typed', rowKind: 'Dynamic' },
    ],
    shown: [{ __rowKey: 'fixed' }, { __rowKey: 'spare', NAME: '  ' }, { __rowKey: 'typed', QTY: 5 }],
    blocked: [],
    warnings: [],
    issues: [],
    editable: () => true,
    ...over,
  };
}

const keys = (cells: ReturnType<typeof needsInputCells>): string[] =>
  cells.map((cell) => `${cell.rowKey}:${cell.columnCode}:${cell.level}:${cell.source}`);

function inputCell(rowKey: string, columnCode: string, methodologies: string[] = []): RequiredInputCell {
  return { rowKey, columnCode, ruleCode: 'ECR-CALC-0437', message: 'm', methodologies };
}

/*
 * ✎ integ-ux-inspector-textsize-required AC-2 (human 29.11, doc 96 Other Equipment 5.08 Tank farms row 1: Issues
 * "input data are missing … Fill in: Quantity", while the grid has no mark). The data shape is from a live copy (EcrLandB22Reh):
 * T5_08 row LTD-A07, monthly columns `Land_Measure_QuantLiquid_Mmm` / `Land_Measure_OperTime_Mmm`, MissingInputs for
 * 202610 (methodologies 8 and 9), the template has no `isRequired` columns. EVERY cell that Issues names and that is empty
 * gets a `warn` mark (amber); a filled one does not; the level is decided ONLY by this model (package C will add one more source here).
 */
describe('needsInputCells: 5.08 Tank farms — кожна комірка «Fill in» з Issues позначена в сітці', () => {
  const LandColumns = [
    { code: 'Land_Status', isRequired: false },
    { code: 'Land_Measure_QuantLiquid_M10', isRequired: false },
    { code: 'Land_Measure_OperTime_M10', isRequired: false },
  ];
  const land = (over: Partial<NeedsInputSources>): NeedsInputSources =>
    sources({
      columns: LandColumns,
      rows: [{ rowKey: 'LTD-A07', rowKind: 'Dynamic' }],
      shown: [{ __rowKey: 'LTD-A07', Land_Status: 1, Land_Measure_OperTime_M10: 720 }],
      ...over,
    });

  it('MissingInputs (рік, місяць 10) називає Quantity і Operating time — позначена лише порожня Quantity, рівнем warn', () => {
    const cells = needsInputCells(
      land({
        issues: [
          {
            rowKey: 'LTD-A07',
            kind: 'MissingInputs',
            methodologyCode: 'ECW_EC_8',
            columns: [{ code: 'Land_Measure_QuantLiquid_M10' }, { code: 'Land_Measure_OperTime_M10' }],
          },
        ],
      }),
    );
    expect(keys(cells)).toEqual(['LTD-A07:Land_Measure_QuantLiquid_M10:warn:calcIssue']);
    const maps = needsInputMaps(cells);
    expect([...maps.warning.keys()]).toEqual(['LTD-A07:Land_Measure_QuantLiquid_M10']);
    expect(maps.blocked.size).toBe(0);
  });

  it('виведена вимога сервера рівнем warn (скрипт без правил, D-578) — теж амбра', () => {
    const cells = needsInputCells(
      land({
        server: [
          { rowKey: 'LTD-A07', columnCode: 'Land_Measure_QuantLiquid_M10', level: 'warn', methodologies: ['ECW_EC_8'] },
        ],
      }),
    );
    expect(keys(cells)).toEqual(['LTD-A07:Land_Measure_QuantLiquid_M10:warn:methodology']);
  });
});

describe('needsInputCells', () => {
  it('Q4: шаблонна колонка — у наперед заданому рядку і в рядку з хоч одним значенням; запасний порожній — ні', () => {
    expect(keys(needsInputCells(sources()))).toEqual(['fixed:NAME:block:template', 'typed:NAME:block:template']);
  });

  it('значення з поточних даних (незбережена правка) знімає позначку; даних ще немає — нічого', () => {
    const filled = sources({ shown: [{ __rowKey: 'fixed', NAME: 'x' }, { __rowKey: 'spare' }, { __rowKey: 'typed', QTY: 5, NAME: 0 }] });
    expect(needsInputCells(filled)).toHaveLength(0);
    expect(needsInputCells(sources({ shown: null }))).toHaveLength(0);
  });

  it('нередаговна комірка (формула, права, поданий аркуш) — без позначки', () => {
    expect(keys(needsInputCells(sources({ editable: (rowKey) => rowKey !== 'fixed' })))).toEqual(['typed:NAME:block:template']);
  });

  it('входи методологій: Block і Warn з рівнем сервера; заповнена комірка й невідомий рядок випадають', () => {
    const cells = needsInputCells(
      sources({
        columns: [{ code: 'NAME', isRequired: false }, ...Columns.slice(1)],
        blocked: [inputCell('fixed', 'FUEL', ['M1'])],
        warnings: [inputCell('typed', 'FUEL', ['M2']), inputCell('typed', 'QTY'), inputCell('gone', 'FUEL')],
      }),
    );
    expect(keys(cells)).toEqual(['fixed:FUEL:block:methodology', 'typed:FUEL:warn:methodology']);
    expect(cells[0]?.methodologies).toEqual(['M1']);
  });

  it('«Missing input» з переліку проблем — warn; інші види проблем не позначають', () => {
    const cells = needsInputCells(
      sources({
        columns: [{ code: 'NAME', isRequired: false }, ...Columns.slice(1)],
        issues: [
          { rowKey: 'fixed', kind: 'MissingInputs', methodologyCode: 'ECW_1', columns: [{ code: 'FUEL' }, { code: 'QTY' }] },
          { rowKey: 'typed', kind: 'NoMatchingRule', columns: [{ code: 'FUEL' }] },
        ],
      }),
    );
    expect(keys(cells)).toEqual(['fixed:FUEL:warn:calcIssue', 'fixed:QTY:warn:calcIssue']);
  });

  it('та сама комірка з кількох джерел — одна позначка, сильніший рівень, методології злито; порядок — рядок, колонка', () => {
    const cells = needsInputCells(
      sources({
        warnings: [inputCell('fixed', 'NAME', ['M2'])],
        issues: [{ rowKey: 'fixed', kind: 'MissingInputs', methodologyCode: 'M3', columns: [{ code: 'NAME' }, { code: 'FUEL' }] }],
      }),
    );
    expect(keys(cells)).toEqual(['fixed:NAME:block:template', 'fixed:FUEL:warn:calcIssue', 'typed:NAME:block:template']);
    expect(cells[0]?.methodologies).toEqual(['M2', 'M3']);
  });

  it('мапи для сітки й лічильники колонок; пояснення — ключі каталогу за джерелом', () => {
    const cells = needsInputCells(sources({ warnings: [inputCell('typed', 'FUEL', ['M1']), inputCell('fixed', 'QTY')] }));
    const maps = needsInputMaps(cells);
    expect([...maps.blocked.keys()]).toEqual(['fixed:NAME', 'typed:NAME']);
    expect([...maps.warning.keys()]).toEqual(['fixed:QTY', 'typed:FUEL']);
    expect(maps.blocked.get('fixed:NAME')).toContain('grid.needsInput.hintTemplate');
    // ✎ DOCUX 27.11: a warning does not promise "the sheet cannot be submitted" - it does not block submission.
    expect(maps.warning.get('typed:FUEL')).toContain('grid.needsInput.hintMethodologyWarn');
    expect(maps.warning.get('fixed:QTY')).toContain('grid.legend.requiredWarn');
    expect([...needsInputByColumn(cells)]).toEqual([
      ['NAME', 2],
      ['QTY', 1],
      ['FUEL', 1],
    ]);
    expect(needsInputHint(cells[0]!)).toContain('hintTemplate');
  });

  // ✎ DOCUX (live pass 27.11): "Type of fuel" is a methodology rule key; once emptied, the row silently dropped out of the calculation.
  // The server (`GET …/required-inputs`) now returns such a key at the `warn` level: amber, counter, F8 - without blocking submission.
  it('попередження сервера (порожній ключ правил) — амбра в мапі попереджень, у лічильнику колонки, без «не подати»', () => {
    const cells = needsInputCells(
      sources({
        columns: [{ code: 'NAME', isRequired: false }, ...Columns.slice(1)],
        server: [
          { rowKey: 'typed', columnCode: 'FUEL', level: 'warn', methodologies: ['ECW_C05_01'] },
          { rowKey: 'fixed', columnCode: 'QTY', level: 'block', methodologies: ['ECW_C05_01'] },
        ],
      }),
    );
    expect(keys(cells)).toEqual(['fixed:QTY:block:methodology', 'typed:FUEL:warn:methodology']);
    const maps = needsInputMaps(cells);
    expect([...maps.warning.keys()]).toEqual(['typed:FUEL']);
    expect(maps.warning.get('typed:FUEL')).toBe('⟦grid.needsInput.hintMethodologyWarn (methodologies=ECW_C05_01)⟧');
    expect(maps.blocked.get('fixed:QTY')).toContain('grid.needsInput.hintMethodology (');
    expect(needsInputByColumn(cells).get('FUEL')).toBe(1);
  });
});

/*
 * ✎ integ-required-inputs-submit-gap AC-2 (human 02.12: "if my equipment did not work this month - then I submitted and
 * there should be no warnings, but if I go back to draft - yes, they must return"). A month column that is submitted or
 * approved (`markedMonthColumns` -> `lockedColumns`) has no "Required" marks; a draft (and one returned to draft) does.
 */
describe('needsInputCells: рядок без місячних даних (P-1203)', () => {
  it('level info від сервера - не позначка й не лічильник; перелік проблем порожній - місячні комірки без «Required»', () => {
    const cells = needsInputCells(
      sources({
        columns: [
          { code: 'FUEL', isRequired: false },
          { code: 'QTY_M12', isRequired: false },
        ],
        rows: [{ rowKey: 'EQ1', rowKind: 'Item' }],
        shown: [{ __rowKey: 'EQ1' }],
        server: [{ rowKey: 'EQ1', columnCode: 'FUEL', level: 'info', methodologies: ['M8'] }],
        issues: [],
      }),
    );

    expect(cells).toEqual([]);
  });

  it('info-комірка: окремий перелік, НЕ в needsInputCells, лічильнику колонки й мапах вимог; заповнена - зникає; вимога тієї ж комірки сильніша', () => {
    const base = {
      columns: [
        { code: 'FUEL', isRequired: false },
        { code: 'QTY_M12', isRequired: false },
      ],
      rows: [{ rowKey: 'EQ1', rowKind: 'Item' }],
      shown: [{ __rowKey: 'EQ1' }],
      server: [{ rowKey: 'EQ1', columnCode: 'FUEL', level: 'info', methodologies: ['M8'] }],
      issues: [],
    };

    const src = sources(base);
    expect(needsInputInfoCells(src)).toEqual([{ rowKey: 'EQ1', columnCode: 'FUEL', methodologies: ['M8'] }]);
    expect(needsInputCells(src)).toEqual([]);
    expect(needsInputByColumn(needsInputCells(src)).size).toBe(0);
    expect(needsInputMaps(needsInputCells(src)).warning.size + needsInputMaps(needsInputCells(src)).blocked.size).toBe(0);
    expect([...needsInputInfoMap(needsInputInfoCells(src)).keys()]).toEqual(['EQ1:FUEL']);

    expect(needsInputInfoCells(sources({ ...base, shown: [{ __rowKey: 'EQ1', FUEL: 'Gas' }] }))).toEqual([]);
    expect(needsInputInfoCells(sources({ ...base, editable: () => false }))).toEqual([]);
    const stronger = sources({ ...base, warnings: [inputCell('EQ1', 'FUEL')] });
    expect(needsInputInfoCells(stronger)).toEqual([]);
    expect(keys(needsInputCells(stronger))).toEqual(['EQ1:FUEL:warn:methodology']);
  });
});
describe('needsInputCells: місяці, заблоковані подаванням, — без позначок; чернетка — з ними', () => {
  const MonthColumns = [
    { code: 'Land_Status', isRequired: false },
    { code: 'QTY_M10', isRequired: false },
    { code: 'QTY_M11', isRequired: false },
  ];
  const month = (statuses: Partial<Record<'QTY_M10' | 'QTY_M11', string>>): NeedsInputSources => {
    const locked = markedMonthColumns(
      (Object.entries(statuses) as [string, string][]).map(([columnCode, sheetStatus]) => ({ tableDefId: 5, columnCode, sheetStatus })) as never,
      5,
    );
    return sources({
      columns: MonthColumns,
      rows: [{ rowKey: 'EQ1', rowKind: 'Item' }],
      shown: [{ __rowKey: 'EQ1', Land_Status: 1 }],
      warnings: [inputCell('EQ1', 'QTY_M10'), inputCell('EQ1', 'QTY_M11')],
      server: [{ rowKey: 'EQ1', columnCode: 'QTY_M10', level: 'warn', methodologies: ['M8'] }],
      issues: [{ rowKey: 'EQ1', kind: 'MissingInputs', methodologyCode: 'M8', columns: [{ code: 'QTY_M10' }, { code: 'QTY_M11' }] }],
      lockedColumns: new Set(locked.keys()),
    });
  };

  it('жовтень подано, листопад — чернетка: позначки лише в листопаді (усі джерела: попередження, сервер, перелік проблем)', () => {
    expect(keys(needsInputCells(month({ QTY_M10: 'Submitted', QTY_M11: 'Draft' })))).toEqual(['EQ1:QTY_M11:warn:methodology']);
  });

  it('затверджений місяць — теж без позначок', () => {
    expect(keys(needsInputCells(month({ QTY_M10: 'Approved', QTY_M11: 'Submitted' })))).toEqual([]);
  });

  it('повернули в чернетку (Draft/Rejected) — позначки повертаються', () => {
    expect(keys(needsInputCells(month({ QTY_M10: 'Draft', QTY_M11: 'Rejected' })))).toEqual([
      'EQ1:QTY_M10:warn:methodology',
      'EQ1:QTY_M11:warn:methodology',
    ]);
  });
});
