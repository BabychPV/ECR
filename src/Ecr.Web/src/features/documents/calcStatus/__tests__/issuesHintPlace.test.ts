import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue } from '@/features/calculationIssues/api';
import { lockedMonthsOf } from '@/features/calculationIssues/useLockedMonths';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';
import { buildDocumentIssues, issueTotals } from '../../issues/documentIssuesModel';
import { hasCalculationProblems, type UnmatchedRows } from '../../useUnmatchedRows';

/**
 * F67: the hint of the chip "Calculated with issues" in the document header sent the person to "the message above the table" and to the
 * tab "Status". There is no such message since the calculation issues live on the Issues tab (D-584), and that tab is called "Messages".
 * For a submitted or approved month whose rows only lack data the Issues tab is empty as well (human 02.12), so the hint has to say that.
 */
const seed = `${readSeedEnCatalog()}\n${readSeedSql()}`;
function text(key: string, lang: string): string {
  return new RegExp(`\\(N'${key.replace(/\./g, '\\.')}', N'${lang}', N'((?:[^']|'')*)'`).exec(seed)?.[1] ?? '';
}

describe.each([
  { lang: 'en', message: /above the table/i, locked: /submitted or approved/, next: /returned for edits/ },
  { lang: 'ru', message: /над таблиц/i, locked: /поданных или утверждённых/, next: /вернуть в работу/ },
  { lang: 'kz', message: /кесте үстінде/i, locked: /тапсырылған немесе бекітілген/, next: /жұмысқа қайтар/ },
])('F67: the hint of "Calculated with issues", $lang', ({ lang, message, locked, next }) => {
  const hint = text('calcStatus.issuesHint', lang);

  it('names no message above the table: there is none', () => {
    expect(hint).not.toBe('');
    expect(hint).not.toMatch(message);
  });

  it('names the tab the reasons are on, as the tab itself is called', () => {
    expect(hint).toContain(`«${text('inspector.tabIssues', lang)}»`);
  });

  it('says why the tab may list nothing for a submitted or approved month, and what to do then', () => {
    expect(hint).toMatch(locked);
    expect(hint).toMatch(next);
  });

  it('an installed database gets the new words too', () => {
    const changed = [...seed.matchAll(new RegExp(`\\(N'calcStatus\\.issuesHint', N'${lang}',\\s*N'(?:[^']|'')*',\\s*N'((?:[^']|'')*)'\\)`, 'g'))];
    expect(changed.length).toBeGreaterThan(0);
    expect(changed.filter((match) => match[1] !== hint)).toEqual([]);
  });
});

/** What the words above rest on: the chip counts the rows, the Issues tab leaves them out. */
describe('F67: rows that only lack data', () => {
  const table = { tableInstanceId: 50, tableDefId: 5, tableCode: 'T5', tableNameL10n: { values: { en: 'T' } }, tableOrdinal: 0, sheetDefId: 7, sheetCode: 'S5', sheetCopyId: null, sheetNameL10n: { values: { en: 'S' } }, sheetOrdinal: 0 } as unknown as DocumentTableDto;
  const issue = { tableCode: 'T5', sheetCopyId: null, rowNumber: 1, rowKey: 'R1', kind: 'MissingInputs', methodologyCode: 'M8', detectedAt: '', monthNumber: 5, columns: [{ code: 'QTY', nameL10n: { values: { en: 'Quantity' } } }] } as unknown as CalculationIssue;
  const rows: UnmatchedRows = { issues: [issue], hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] };

  it.each([
    ['Draft', 1],
    ['Submitted', 0],
    ['Approved', 0],
  ])('%s: the chip warns, the Issues tab lists %i', (sheetStatus, listed) => {
    const lockedMonths = lockedMonthsOf([{ monthColumns: [{ tableDefId: 5, columnCode: 'QTY_M05', monthNumber: 5, periodKey: 202605, sheetStatus }] as never }]);
    const names = { rowName: () => 'row', columnName: () => 'column' };
    const issues = buildDocumentIssues({ tables: [table], periodKey: 202600, yearLayout: true, messages: [], calc: [{ periodKey: 202605, rows }], needsInput: [], attention: [], edited: new Set(), names, lockedMonths });

    expect(hasCalculationProblems(rows)).toBe(true);
    expect(issueTotals(issues, 'S5').document).toBe(listed);
  });
});
