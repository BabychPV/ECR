import { describe, expect, it } from 'vitest';
import type { CalculationIssues } from '@/features/calculationIssues/api';
import { issueWarningCount } from '../issueWarning';

/** ✎ fx-doc-workflow-ux AC-1 (A-05): скільки проблем розрахунку називає діалог подання/затвердження. */
const base = { items: [], formulaErrors: null, formulaErrorTotal: null, sourceIssues: null } as unknown as CalculationIssues;
const issue = (kind: string, monthNumber: number | null = null) => ({ kind, monthNumber }) as never;

describe('issueWarningCount', () => {
  it('немає даних чи проблем — 0 (попередження немає)', () => {
    expect(issueWarningCount(undefined, null)).toBe(0);
    expect(issueWarningCount(base, null)).toBe(0);
  });

  it('рахує правила, помилки формул і проблеми джерела; відсіяні фільтром активності — ні', () => {
    const data = {
      ...base,
      items: [issue('NoMatchingRule'), issue('MissingInputs'), issue('RowInactive')],
      formulaErrors: [{}, {}],
      formulaErrorTotal: 5,
      sourceIssues: [{}],
    } as unknown as CalculationIssues;

    expect(issueWarningCount(data, null)).toBe(2 + 5 + 1);
  });

  it('річний документ: лише місяць, що вирішується', () => {
    const data = { ...base, items: [issue('NoMatchingRule', 3), issue('NoMatchingRule', 4), issue('MissingInputs', 4)] } as unknown as CalculationIssues;

    expect(issueWarningCount(data, 4)).toBe(2);
    expect(issueWarningCount(data, 3)).toBe(1);
    expect(issueWarningCount(data, 9)).toBe(0);
  });
});