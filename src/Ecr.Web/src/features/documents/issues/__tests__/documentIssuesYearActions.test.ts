import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { buildDocumentIssues, type IssueNames, type IssueSources } from '../documentIssuesModel';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-3): у річному вигляді знахідка перевірки місяця, заблокованого робочим
 * процесом (подано / погоджено), не показується й не рахується; решта місяців — як було.
 */
const Tbl = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'S1',
  sheetCopyId: null,
  sheetDefId: 7,
  sheetNameL10n: { values: { en: 'Sheet' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 10,
  tableNameL10n: { values: { en: 'Table' } },
  tableOrdinal: 0,
} as DocumentTableDto;

const names: IssueNames = { rowName: (_i, rowKey) => rowKey, columnName: (_i, code) => code };

function finding(partial: Partial<ValidationFindingDto>): ValidationFindingDto {
  return {
    blocksSave: false,
    columnCode: 'C1',
    message: 'Over the cap',
    rowKey: 'R1',
    ruleCode: 'CAP',
    severity: 'Error',
    tableDefId: 1,
    ...partial,
  } as ValidationFindingDto;
}

function sources(messages: readonly ValidationFindingDto[], extra: Partial<IssueSources> = {}): IssueSources {
  return { tables: [Tbl], periodKey: 202601, yearLayout: true, messages, calc: [], needsInput: [], attention: [], edited: new Set(), names, ...extra };
}

describe('AC-3: знахідка перевірки заблокованого місяця не рахується в річному вигляді', () => {
  const december = finding({ periodKey: 202612 });
  const january = finding({ periodKey: 202601 });

  it('місяць грудня подано — його знахідка не в пункті й не в лічильнику; січнева лишається', () => {
    const locked = new Set([lockedMonthKey(1, 202612)]);
    const issues = buildDocumentIssues(sources([january, december], { lockedMonths: locked }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ count: 1, periods: [202601] });
  });

  it('місяць не заблоковано (повернули в чернетку) — знахідка грудня повертається', () => {
    const issues = buildDocumentIssues(sources([january, december], { lockedMonths: new Set<string>() }));

    expect(issues.items[0]).toMatchObject({ count: 2, periods: [202601, 202612] });
  });

  it('заблоковано інший місяць або іншу таблицю — знахідка не зникає', () => {
    const issues = buildDocumentIssues(
      sources([december], { lockedMonths: new Set([lockedMonthKey(1, 202611), lockedMonthKey(2, 202612)]) }),
    );

    expect(issues.items[0]).toMatchObject({ count: 1, periods: [202612] });
  });

  it('не річний вигляд — замок не діє на знахідки (лише «Missing input»)', () => {
    const issues = buildDocumentIssues(
      sources([finding({ periodKey: 202601 })], { yearLayout: false, lockedMonths: new Set([lockedMonthKey(1, 202601)]) }),
    );

    expect(issues.items).toHaveLength(1);
  });
});
