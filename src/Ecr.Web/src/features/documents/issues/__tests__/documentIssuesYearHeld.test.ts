import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue } from '@/features/calculationIssues/api';
import { countByTable } from '@/features/calculationIssues/calculationIssuesModel';
import { readSeedEnCatalog } from '@/test/seedSql';
import { heldMonthsOf } from '../../unmatchedRowsModel';
import type { UnmatchedRows } from '../../useUnmatchedRows';
import { buildDocumentIssues, issueTotals, type IssueSources } from '../documentIssuesModel';

/** One value for the whole year keeps the approved number: the item names the columns and the approved months, not January. */
const Table = {
  tableInstanceId: 11,
  tableDefId: 1,
  tableCode: 'T1',
  tableNameL10n: { values: { en: 'Table one' } },
  tableOrdinal: 0,
  sheetDefId: 1,
  sheetCode: 'A',
  sheetNameL10n: { values: { en: 'Sheet A' } },
  sheetOrdinal: 0,
  sheetCopyId: null,
  copyOrdinal: 1,
} as unknown as DocumentTableDto;

const held = (code: string, months: string): CalculationIssue =>
  ({
    tableCode: 'T1',
    sheetCopyId: null,
    rowNumber: 0,
    rowKey: 'R1',
    kind: 'YearResultHeld',
    methodologyCode: 'M',
    detectedAt: '',
    columns: [{ code, nameL10n: { values: { en: `Name of ${code}` } } }],
    monthNumber: 1,
    stepCode: code,
    errorCode: months,
    affectedCount: 2,
  }) as unknown as CalculationIssue;

const sources = (issues: readonly CalculationIssue[]): IssueSources =>
  ({
    tables: [Table],
    periodKey: 202605,
    yearLayout: true,
    messages: null,
    edited: new Set(),
    needsInput: [],
    attention: [],
    calc: [
      {
        periodKey: 202601,
        rows: { issues, hints: [], formulaErrors: [], formulaErrorTotal: 0, truncatedFormulaErrors: false, finishedAt: null, sourceIssues: [] } as unknown as UnmatchedRows,
      },
    ],
    names: { rowName: () => 'Row 1', columnName: (_: number, code: string) => code },
  }) as unknown as IssueSources;

describe('a value of the whole year kept by an approved month', () => {
  it('is one warning with the columns and the approved months, without the month it is calculated in', () => {
    const issues = buildDocumentIssues(sources([held('Z1', '001000000000'), held('Z2', '001010000000')]));

    expect(issues.items).toHaveLength(1);
    const [item] = issues.items;
    expect(item).toMatchObject({ severity: 'warning', causeKind: 'yearHeld', count: 2, unit: 'issues', periods: [] });
    expect(item?.problem).toContain('Name of Z1');
    expect(item?.problem).toContain('Name of Z2');
    expect(item?.why).toContain('March');
    expect(item?.why).toContain('May');
    expect(`${item?.where ?? ''}${item?.why ?? ''}`).not.toMatch(/January|Jan\b/);
    expect(item?.target).toMatchObject({ type: 'cell', tableInstanceId: 11, rowKey: 'R1', columnCode: 'Z1' });
    expect(issueTotals(issues, 'A')).toMatchObject({ sheet: 2, sheetErrors: 0 });
  });

  it('says when a new number comes once every month is returned', () => {
    const [item] = buildDocumentIssues(sources([held('Z1', '000000000000')])).items;

    expect(item?.why).toContain('yearHeld.whyReleased');
    expect(readSeedEnCatalog()).toMatch(/yearHeld\.whyReleased', N'en', N'[^']*first month/);
  });

  it('says that the kept value comes from the earlier methodology when the column has another one now', () => {
    const { items } = buildDocumentIssues(sources([held('Z1', '001000000000M'), held('Z2', '001000000000')]));

    expect(items).toHaveLength(2);
    const changed = items.find((item) => item.causeKind === 'yearHeldMethodology');
    expect(changed).toMatchObject({ severity: 'warning', count: 1, periods: [] });
    expect(changed?.problem).toContain('Name of Z1');
    expect(changed?.problem).not.toContain('Name of Z2');
    expect(changed?.why).toContain('yearHeld.whyMethodology');
    expect(changed?.why).toContain('March');
    expect(readSeedEnCatalog()).toMatch(/yearHeld\.whyMethodology', N'en', N'[^']*rows added after the approval/);
    expect(items.find((item) => item.causeKind === 'yearHeld')?.why).not.toContain('whyMethodology');
  });

  it('says why rows added after the approval of the first month have no value, apart from the kept ones', () => {
    const missing = { ...held('Z1', '100000000000'), kind: 'YearResultMissing' } as CalculationIssue;
    const issues = buildDocumentIssues(sources([missing, held('Z2', '001000000000')])).items;

    expect(issues.map((item) => item.causeKind).sort()).toEqual(['yearHeld', 'yearMissing']);
    const item = issues.find((one) => one.causeKind === 'yearMissing');
    expect(item).toMatchObject({ severity: 'warning', count: 1, periods: [] });
    expect(item?.problem).toContain('yearMissing.problem');
    expect(item?.problem).toContain('Name of Z1');
    expect(item?.why).toContain('January');
    expect(item?.target).toMatchObject({ type: 'cell', tableInstanceId: 11, rowKey: 'R1', columnCode: 'Z1' });
    expect(countByTable([missing, held('Z2', '001000000000')]).get('T1')).toBe(2);
    expect(readSeedEnCatalog()).toMatch(/yearMissing\.why', N'en', N'[^']*return the sheet to draft/);
  });

  it('says that data of another month changed after the calculation, apart from the numbers a run has compared', () => {
    const outdated = { ...held('Z1', '100000000000'), kind: 'YearResultOutdated' } as CalculationIssue;
    const issues = buildDocumentIssues(sources([outdated, held('Z2', '001000000000')])).items;

    expect(issues.map((item) => item.causeKind).sort()).toEqual(['yearHeld', 'yearOutdated']);
    const item = issues.find((one) => one.causeKind === 'yearOutdated');
    expect(item).toMatchObject({ severity: 'warning', count: 1, periods: [] });
    expect(item?.problem).toContain('Name of Z1');
    expect(item?.why).toContain('yearOutdated.why');
    expect(item?.why).toContain('January');
    expect(item?.target).toMatchObject({ type: 'cell', tableInstanceId: 11, rowKey: 'R1', columnCode: 'Z1' });
    expect(countByTable([outdated, held('Z2', '001000000000')]).get('T1')).toBe(2);
    expect(readSeedEnCatalog()).toMatch(/yearOutdated\.why', N'en', N'[^']*has not been calculated again[^']*return the sheet to draft/);
  });

  it('is not counted as a row without a rule at the table', () => {
    const rule = { ...held('Z1', ''), kind: 'NoMatchingRule' } as CalculationIssue;

    expect(countByTable([held('Z1', '001000000000'), rule]).get('T1')).toBe(2);
  });

  it('reads the months from the digits', () => {
    expect(heldMonthsOf('100000000001')).toEqual([1, 12]);
    expect(heldMonthsOf(null)).toEqual([]);
  });
});
