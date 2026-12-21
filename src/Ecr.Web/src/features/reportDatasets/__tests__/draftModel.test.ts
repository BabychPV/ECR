import { describe, expect, it } from 'vitest';
import {
  addColumn,
  addJoin,
  isValidJoinAlias,
  joinsOf,
  joinUsage,
  nextJoinAlias,
  removeJoin,
  updateJoin,
  type DatasetJoinSpec,
  addSource,
  addSuccessor,
  contractDiff,
  dataColumns,
  emptySpec,
  isValidCode,
  isYearMonth,
  mapOf,
  mapText,
  moveColumn,
  newSource,
  nextYearMonth,
  parseSpecText,
  previousYearMonth,
  removeColumn,
  removeSource,
  setBoundary,
  setMap,
  specFromTable,
  timelineIssues,
  unmappedCells,
  addUnreadColumns,
  unreadSourceColumns,
  updateColumn,
  type DatasetSourceSchema,
  type DatasetSpec,
  type SourceRef,
} from '../draftModel';

const ref: SourceRef = {
  templateCode: 'Land',
  sheetCode: 'Water',
  tableCode: 'Intake',
  shape: 'Wide',
};

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    {
      name: '_ProjectId',
      kind: 'Key',
      typeName: 'int',
      isService: true,
      isCompanion: false,
    },
    {
      name: 'Source',
      kind: 'Text',
      typeName: 'nvarchar',
      isService: false,
      isCompanion: false,
    },
    {
      name: 'Volume',
      kind: 'Number',
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    },
    {
      name: 'Volume_Unit',
      kind: 'Text',
      typeName: 'nvarchar',
      isService: false,
      isCompanion: true,
    },
  ],
};

/** A source by number (from 1); the test fails if it is absent. */
function src(spec: DatasetSpec, ordinal: number): DatasetSpec['sources'][number] {
  const source = spec.sources[ordinal - 1];
  if (!source) {
    throw new Error(`no source ${String(ordinal)}`);
  }

  return source;
}

function twoSources(): DatasetSpec {
  const spec = specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema);
  return addSource(spec, newSource({ ...ref, tableCode: 'Intake2' }));
}

describe('коди й місяці', () => {
  it('код — латинська літера, далі літери, цифри й підкреслення', () => {
    expect(isValidCode('Volume_2')).toBe(true);
    expect(isValidCode('_ProjectId')).toBe(false);
    expect(isValidCode('2Volume')).toBe(false);
    expect(isValidCode('Обсяг')).toBe(false);
    expect(isValidCode('')).toBe(false);
  });

  it('місяць yyyymm і сусідні місяці через межу року', () => {
    expect(isYearMonth(202612)).toBe(true);
    expect(isYearMonth(202613)).toBe(false);
    expect(isYearMonth(202600)).toBe(false);
    expect(isYearMonth(2026.5)).toBe(false);
    expect(nextYearMonth(202612)).toBe(202701);
    expect(nextYearMonth(202601)).toBe(202602);
    expect(previousYearMonth(202701)).toBe(202612);
    expect(previousYearMonth(202603)).toBe(202602);
  });
});

describe('набір із таблиці', () => {
  it('бере лише колонки даних і мапить їх один до одного', () => {
    expect(dataColumns(schema).map((column) => column.name)).toEqual(['Source', 'Volume']);

    const spec = specFromTable('WaterIntake', { en: 'Water intake' }, 'SSRS', ref, schema);
    expect(spec.columns).toEqual([
      { code: 'Source', kind: 'Text' },
      { code: 'Volume', kind: 'Number' },
    ]);
    expect(spec.sources).toHaveLength(1);
    expect(src(spec, 1).map).toEqual({
      Source: { kind: 'Column', column: 'Source' },
      Volume: { kind: 'Column', column: 'Volume' },
    });
    expect(spec.consumer).toBe('SSRS');
    expect(unmappedCells(spec)).toEqual([]);
  });
});

describe('відповідності', () => {
  it('нове джерело без пропозицій — усі його клітинки незаповнені', () => {
    expect(unmappedCells(twoSources())).toEqual([
      { column: 'Source', source: 2 },
      { column: 'Volume', source: 2 },
    ]);
  });

  it('пропозиції автомапінгу стають відповідностями лише там, де сервер знайшов пару', () => {
    const base = specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema);
    const spec = addSource(base, newSource({ ...ref, tableCode: 'Intake2' }), [
      {
        columnCode: 'Source',
        sourceColumn: 'SourceName',
        confidence: 'Renamed',
      },
      { columnCode: 'Volume', sourceColumn: null, confidence: 'None' },
      { columnCode: 'Unknown', sourceColumn: 'X', confidence: 'Exact' },
    ]);

    expect(src(spec, 2).map).toEqual({
      Source: { kind: 'Column', column: 'SourceName' },
    });
  });

  it('ставить одну відповідність у кілька клітинок і очищує їх', () => {
    const first = { column: 'Source', source: 2 };
    const second = { column: 'Volume', source: 2 };
    const filled = setMap(twoSources(), [first, second], { kind: 'Empty' });
    expect(unmappedCells(filled)).toEqual([]);
    expect(mapOf(filled, first)).toEqual({ kind: 'Empty' });
    expect(mapOf(filled, { column: 'Source', source: 1 })).toEqual({
      kind: 'Column',
      column: 'Source',
    });

    expect(unmappedCells(setMap(filled, [second], null))).toEqual([second]);
  });

  it('код колонки в мапі шукається без регістру і не дублюється', () => {
    const spec = twoSources();
    src(spec, 2).map = { source: { kind: 'Empty' } };

    expect(mapOf(spec, { column: 'Source', source: 2 })).toEqual({
      kind: 'Empty',
    });
    const next = setMap(spec, [{ column: 'Source', source: 2 }], {
      kind: 'Constant',
      value: 'x',
    });
    expect(src(next, 2).map).toEqual({
      Source: { kind: 'Constant', value: 'x' },
    });
  });

  it('не змінює вхідний опис', () => {
    const spec = twoSources();
    const copy = structuredClone(spec);
    setMap(spec, [{ column: 'Source', source: 2 }], { kind: 'Empty' });
    removeColumn(spec, 'Volume');
    moveColumn(spec, 'Volume', 0);
    removeSource(spec, 1);
    expect(spec).toEqual(copy);
  });

  it('короткий напис клітинки', () => {
    expect(mapText(undefined)).toBe('');
    expect(mapText({ kind: 'Column', column: 'Volume' })).toBe('Volume');
    expect(mapText({ kind: 'Column', column: 'Number', join: 'permit' })).toBe('permit.Number');
    expect(mapText({ kind: 'FirstNonEmpty', columns: ['A', 'B'] })).toBe('A ▸ B');
    expect(mapText({ kind: 'Constant', value: '0' })).toBe('= 0');
    expect(mapText({ kind: 'Service', service: 'year' })).toBe('@year');
    expect(mapText({ kind: 'Empty' })).toBe('∅');
  });
});

describe('колонки', () => {
  it('додає в кінець і не дублює наявний код', () => {
    const spec = addColumn(twoSources(), { code: 'Note', kind: 'Text' });
    expect(spec.columns.map((column) => column.code)).toEqual(['Source', 'Volume', 'Note']);
    expect(addColumn(spec, { code: 'note', kind: 'Number' })).toBe(spec);
  });

  it('зміна коду переносить відповідності; зайнятий код не приймається', () => {
    const spec = twoSources();
    const renamed = updateColumn(spec, 'Volume', { code: 'Amount' });
    expect(renamed.columns.map((column) => column.code)).toEqual(['Source', 'Amount']);
    expect(src(renamed, 1).map).toEqual({
      Source: { kind: 'Column', column: 'Source' },
      Amount: { kind: 'Column', column: 'Volume' },
    });

    expect(updateColumn(spec, 'Volume', { code: 'source' })).toBe(spec);
    expect(updateColumn(spec, 'Volume', { kind: 'Text' }).columns[1]).toEqual({
      code: 'Volume',
      kind: 'Text',
    });
  });

  it('видалення забирає й відповідності', () => {
    const spec = removeColumn(twoSources(), 'Volume');
    expect(spec.columns.map((column) => column.code)).toEqual(['Source']);
    expect(Object.keys(src(spec, 1).map)).toEqual(['Source']);
  });

  it('переставляє колонку, індекс поза межами притискається', () => {
    const spec = addColumn(twoSources(), { code: 'Note', kind: 'Text' });
    expect(moveColumn(spec, 'Note', 0).columns.map((column) => column.code)).toEqual(['Note', 'Source', 'Volume']);
    expect(moveColumn(spec, 'Source', 99).columns.map((column) => column.code)).toEqual(['Volume', 'Note', 'Source']);
    expect(moveColumn(spec, 'Source', 0)).toBe(spec);
  });
});

describe('джерела і смуга часу', () => {
  it('наступник закриває попередника місяцем раніше — без перетину й дірки', () => {
    const base = specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema);
    const spec = addSuccessor(base, 1, newSource({ ...ref, tableCode: 'Intake2' }), 202701);

    expect(src(spec, 1).toYearMonth).toBe(202612);
    expect(src(spec, 2).fromYearMonth).toBe(202701);
    expect(src(spec, 2).succeeds).toBe(1);
    expect(timelineIssues(spec)).toEqual([]);
  });

  it('бачить перетин, дірку й незакриту межу', () => {
    const base = addSuccessor(
      specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema),
      1,
      newSource({ ...ref, tableCode: 'Intake2' }),
      202701,
    );

    expect(timelineIssues(setBoundary(base, 2, 'from', 202612))).toEqual([{ kind: 'overlap', source: 2, previous: 1 }]);
    expect(timelineIssues(setBoundary(base, 2, 'from', 202703))).toEqual([{ kind: 'gap', source: 2, previous: 1 }]);
    expect(timelineIssues(setBoundary(base, 1, 'to', null))).toEqual([{ kind: 'open', source: 2, previous: 1 }]);
  });

  it('джерела без наступництва смуга часу не порівнює', () => {
    expect(timelineIssues(twoSources())).toEqual([]);
  });

  it('видалення джерела зсуває або знімає наступництво', () => {
    let spec = twoSources();
    spec = addSource(spec, {
      ...newSource({ ...ref, tableCode: 'Intake3' }),
      succeeds: 2,
    });
    spec = addSource(spec, {
      ...newSource({ ...ref, tableCode: 'Intake4' }),
      succeeds: 3,
    });

    const withoutFirst = removeSource(spec, 1);
    expect(withoutFirst.sources.map((source) => source.succeeds)).toEqual([null, 1, 2]);

    const withoutSecond = removeSource(spec, 2);
    expect(withoutSecond.sources.map((source) => source.succeeds)).toEqual([null, null, 2]);
  });
});

describe('різниця контракту', () => {
  it('без діючої редакції всі колонки нові', () => {
    const draft = twoSources();
    expect(contractDiff(null, draft)).toEqual({
      added: ['Source', 'Volume'],
      removed: [],
      retyped: [],
      reordered: false,
      sourcesBefore: 0,
      sourcesAfter: 2,
    });
  });

  it('називає додані, прибрані, перетиповані колонки і зміну порядку', () => {
    const published = addColumn(twoSources(), { code: 'Note', kind: 'Text' });
    let draft = removeColumn(published, 'Note');
    draft = addColumn(draft, { code: 'Permit', kind: 'Text' });
    draft = updateColumn(draft, 'Volume', { kind: 'Text' });
    draft = moveColumn(draft, 'Volume', 0);

    expect(contractDiff(published, draft)).toEqual({
      added: ['Permit'],
      removed: ['Note'],
      retyped: [{ code: 'Volume', from: 'Number', to: 'Text' }],
      reordered: true,
      sourcesBefore: 2,
      sourcesAfter: 2,
    });
  });

  it('порожній опис має версію формату', () => {
    expect(emptySpec('A', { en: 'A' }).schema).toBe(1);
  });
});

describe('файл опису', () => {
  it('приймає JSON-обʼєкт і відкидає решту', () => {
    const spec = twoSources();
    expect(parseSpecText(JSON.stringify(spec))).toEqual(spec);
    expect(parseSpecText('[1, 2]')).toBeNull();
    expect(parseSpecText('"text"')).toBeNull();
    expect(parseSpecText('null')).toBeNull();
    expect(parseSpecText('{ not json')).toBeNull();
  });
});

describe('приєднання', () => {
  const permit: DatasetJoinSpec = {
    alias: 'permit',
    kind: 'PermitHeader',
    target: { permitType: 'Water' },
    keys: [{ source: 'PermitId', target: '_PermitId', from: 'header' }],
  };

  function withJoin(): DatasetSpec {
    const spec = addJoin(twoSources(), 1, permit);
    return setMap(spec, [{ column: 'Source', source: 1 }], {
      kind: 'Column',
      column: 'Number',
      join: 'permit',
    });
  }

  it('псевдонім: латиниця, цифри, підкреслення; header зарезервовано', () => {
    expect(isValidJoinAlias('permit_1')).toBe(true);
    expect(isValidJoinAlias('Header')).toBe(false);
    expect(isValidJoinAlias('1permit')).toBe(false);
    expect(isValidJoinAlias('')).toBe(false);
  });

  it('додає приєднання до стелі й пропонує вільний псевдонім', () => {
    let spec = twoSources();
    for (let n = 0; n < 8; n += 1) {
      spec = addJoin(spec, 1, {
        ...permit,
        alias: nextJoinAlias(joinsOf(spec, 1)),
      });
    }

    expect(joinsOf(spec, 1).map((join) => join.alias)).toEqual(['join1', 'join2', 'join3', 'join4', 'join5', 'join6']);
    expect(joinsOf(spec, 2)).toEqual([]);
  });

  it('зміна псевдоніма переносить відповідності', () => {
    const spec = updateJoin(withJoin(), 1, 0, { alias: 'license' });

    expect(joinsOf(spec, 1)[0]?.alias).toBe('license');
    expect(mapOf(spec, { column: 'Source', source: 1 })).toEqual({
      kind: 'Column',
      column: 'Number',
      join: 'license',
    });
    expect(joinUsage(spec, 1, 'license')).toBe(1);
    expect(joinUsage(spec, 1, 'permit')).toBe(0);
  });

  it('видалення приєднання очищує клітинки, що з нього брали, і лишає решту', () => {
    const spec = removeJoin(withJoin(), 1, 0);

    expect(src(spec, 1).joins).toBeNull();
    expect(mapOf(spec, { column: 'Source', source: 1 })).toBeUndefined();
    expect(mapOf(spec, { column: 'Volume', source: 1 })).toEqual({
      kind: 'Column',
      column: 'Volume',
    });
  });

  it('чужий індекс чи джерело нічого не міняє', () => {
    const spec = withJoin();
    expect(updateJoin(spec, 1, 5, { alias: 'x' })).toBe(spec);
    expect(removeJoin(spec, 9, 0)).toBe(spec);
  });
});

describe('непрочитані колонки джерела', () => {
  const grown: DatasetSourceSchema = {
    ...schema,
    columns: [
      ...schema.columns,
      { name: 'Depth', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false },
      { name: 'Note', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false },
    ],
  };

  it('знаходить лише колонки даних, яких джерело не читає', () => {
    const spec = specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema);

    expect(unreadSourceColumns(spec, 1, schema)).toEqual([]);
    expect(unreadSourceColumns(spec, 1, grown).map((column) => column.name)).toEqual(['Depth', 'Note']);
    expect(unreadSourceColumns(spec, 9, grown)).toEqual([]);
  });

  it('колонка, прочитана через «першу непорожню», непрочитаною не вважається; з приєднання — не рахується', () => {
    let spec = specFromTable('WaterIntake', { en: 'Water intake' }, null, ref, schema);
    spec = setMap(spec, [{ column: 'Source', source: 1 }], { kind: 'FirstNonEmpty', columns: ['Source', 'note'] });
    spec = setMap(spec, [{ column: 'Volume', source: 1 }], { kind: 'Column', column: 'Depth', join: 'header' });

    expect(unreadSourceColumns(spec, 1, grown).map((column) => column.name)).toEqual(['Volume', 'Depth']);
  });

  it('додає колонки набору з відповідністю для цього джерела і не чіпає решту', () => {
    const next = addUnreadColumns(twoSources(), 1, grown);

    expect(next.columns.map((column) => `${column.code}:${column.kind}`)).toEqual(['Source:Text', 'Volume:Number', 'Depth:Number', 'Note:Text']);
    expect(src(next, 1).map['Depth']).toEqual({ kind: 'Column', column: 'Depth' });
    expect(Object.keys(src(next, 2).map)).toEqual([]);
    expect(unreadSourceColumns(next, 1, grown)).toEqual([]);
  });

  it('наявну колонку набору з тим самим кодом заповнює, а зайняту клітинку не перезаписує', () => {
    let spec = addColumn(twoSources(), { code: 'depth', kind: 'Number' });
    spec = addColumn(spec, { code: 'Note', kind: 'Text' });
    spec = setMap(spec, [{ column: 'Note', source: 1 }], { kind: 'Constant', value: '-' });

    const next = addUnreadColumns(spec, 1, grown);

    expect(next.columns.map((column) => column.code)).toEqual(['Source', 'Volume', 'depth', 'Note']);
    expect(src(next, 1).map['depth']).toEqual({ kind: 'Column', column: 'Depth' });
    expect(src(next, 1).map['Note']).toEqual({ kind: 'Constant', value: '-' });
  });
});
