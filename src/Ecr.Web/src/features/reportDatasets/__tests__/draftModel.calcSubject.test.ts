import { describe, expect, it } from 'vitest';
import {
  CALC_PERMIT_JOIN_ALIAS,
  calcSubjectRef,
  dataColumns,
  isCalcSubjectSource,
  newSource,
  sourceRefOf,
  specFromTable,
  type DatasetSourceSchema,
} from '../draftModel';
import { sourceColumnsQuery } from '../api';

/** The flow view `rpt.cs_<Code>` per the PR-2b contract: service `_…`, `ProjectId`, `ProjectCode` and the flow configuration columns. */
const Stream: DatasetSourceSchema = {
  viewName: 'cs_FLARE300',
  exists: true,
  columns: [
    { name: '_PeriodKey', typeName: 'int', kind: 'Number', isService: true, isCompanion: false },
    { name: '_PermitId', typeName: 'int', kind: 'Number', isService: true, isCompanion: false },
    { name: 'ProjectId', typeName: 'int', kind: 'Number', isService: false, isCompanion: false },
    { name: 'ProjectCode', typeName: 'nvarchar', kind: 'Text', isService: false, isCompanion: false },
    { name: 'Source', typeName: 'nvarchar', kind: 'Text', isService: false, isCompanion: false },
    { name: 'CO2', typeName: 'decimal', kind: 'WideNumber', isService: false, isCompanion: false },
  ],
  permitKeys: null,
};

describe('джерело «Зовнішній розрахунок» (integ-calc-pi-3)', () => {
  it('нове джерело потоку: порожні коди таблиці, код потоку, шапка дозволу за _PermitId', () => {
    const source = newSource(calcSubjectRef('FLARE300'), 'AIR');

    expect([source.templateCode, source.sheetCode, source.tableCode, source.shape, source.calcSubjectCode]).toEqual([
      '',
      '',
      '',
      'CalcSubject',
      'FLARE300',
    ]);
    expect(source.joins).toEqual([
      {
        alias: CALC_PERMIT_JOIN_ALIAS,
        kind: 'PermitHeader',
        target: { permitType: 'AIR', table: null, registry: null, sheet: null },
        keys: [{ source: '_PermitId', target: '_EntryId', from: null, asOf: null }],
      },
    ]);
    expect(isCalcSubjectSource(source)).toBe(true);
  });

  it('потік без типу дозволу — без приєднань; таблиця шаблону коду потоку не має', () => {
    expect(newSource(calcSubjectRef('FLARE300')).joins).toBeNull();
    const table = newSource({ templateCode: 'Land', sheetCode: 'S', tableCode: 'T', shape: 'Wide' });
    expect(table.calcSubjectCode).toBeUndefined();
    expect(isCalcSubjectSource(table)).toBe(false);
  });

  it('колонки набору з потоку — без службових, ProjectId і ProjectCode; число потоку — «широке число»', () => {
    expect(dataColumns(Stream, 'CalcSubject').map((column) => column.name)).toEqual(['Source', 'CO2']);
    const spec = specFromTable('Flares', { en: 'Flares' }, null, calcSubjectRef('FLARE300'), Stream, 'AIR');
    expect(spec.columns.map((column) => [column.code, column.kind])).toEqual([
      ['Source', 'Text'],
      ['CO2', 'WideNumber'],
    ]);
    expect(spec.sources[0]?.map['CO2']).toEqual({ kind: 'Column', column: 'CO2' });
    expect(spec.sources[0]?.joins?.[0]?.alias).toBe(CALC_PERMIT_JOIN_ALIAS);
  });

  it('посилання й ключ кешу колонок джерела потоку — за кодом потоку', () => {
    const source = newSource(calcSubjectRef('FLARE300'));
    const other = newSource(calcSubjectRef('FLARE301'));

    expect(sourceRefOf(source)).toEqual(calcSubjectRef('FLARE300'));
    expect(sourceColumnsQuery(sourceRefOf(source)).queryKey).not.toEqual(sourceColumnsQuery(sourceRefOf(other)).queryKey);
  });
});
