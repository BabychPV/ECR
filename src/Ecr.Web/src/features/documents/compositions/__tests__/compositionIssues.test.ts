import { describe, expect, it } from 'vitest';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';
import type { CalculationIssues } from '@/features/calculationIssues/api';
import { issueWarningCount } from '@/features/workflow/issueWarning';
import { buildDocumentIssues } from '../../issues/documentIssuesModel';
import { compositionIssues, distinctCompositions, type CompositionIssue } from '../compositionIssues';

/** Months calculated with a gas composition that does not add up to 100 %. Invented names. */
const named = (periodKey: number, caseEntryId: number, sum: string): CompositionIssue => ({
  periodKey,
  caseEntryId,
  sum,
  count: 1,
  streamName: 'Stream 4',
  caseName: 'Case A',
  validFrom: '2026-01-01',
});
const unnamed = (periodKey: number, caseEntryId: number | null, sum: string | null, count = 1): CompositionIssue => ({
  periodKey,
  caseEntryId,
  sum,
  count,
});
const answer = (compositions: CompositionIssue[]) => ({ items: [], compositions }) as unknown as CalculationIssues;

describe('wrong gas compositions in Issues', () => {
  it('are one warning of the document for each composition, with the name and the sum', () => {
    const issues = buildDocumentIssues({
      tables: [],
      periodKey: 202601,
      yearLayout: false,
      messages: null,
      calc: [],
      needsInput: [],
      attention: [],
      edited: new Set(),
      names: { rowLabel: () => '', columnLabel: () => '' } as never,
      compositions: compositionIssues([named(202601, 11, '95'), named(202601, 12, '0')], false),
    });

    expect(issues.items.map((item) => [item.severity, item.sheetKey, item.count, item.target])).toEqual([
      ['warning', null, 1, null],
      ['warning', null, 1, null],
    ]);
    const problems = issues.items.map((item) => item.problem).join('\n');
    expect(problems).toContain('inspector.issues.composition.sum');
    expect(problems).toContain('inspector.issues.composition.empty');
    expect(issues.items[0]!.why).toContain('inspector.issues.composition.correct');
  });

  it('without the right to see compositions have no name and send to somebody who manages them', () => {
    const items = compositionIssues([unnamed(202601, 11, '95'), unnamed(202601, null, null, 7)], false);

    expect(items[0]!.problem).toContain('inspector.issues.composition.sumUnnamed');
    expect(items[1]!.problem).toContain('inspector.issues.composition.more');
    expect(items.every((item) => item.why!.includes('inspector.issues.composition.ask'))).toBe(true);
  });

  it('of the original and of a sheet copy are one', () => {
    const both = distinctCompositions([
      answer([named(202601, 11, '95'), unnamed(202601, null, null, 2)]),
      answer([named(202601, 11, '95'), unnamed(202601, null, null, 5)]),
      undefined,
      {} as never,
    ]);

    expect(both.map((issue) => [issue.caseEntryId, issue.count])).toEqual([
      [11, 1],
      [null, 5],
    ]);
  });

  it('of a year are one entry with its months, another sum is another entry', () => {
    const items = compositionIssues([named(202602, 11, '95'), named(202601, 11, '95'), named(202603, 11, '97')], true);

    expect(items.map((item) => [item.periods, item.count, item.unit])).toEqual([
      [[202601, 202602], 2, 'months'],
      [[202603], 1, 'months'],
    ]);
  });

  it('are in the number the submit and approve dialogs name, of the asked month only', () => {
    const data = answer([named(202601, 11, '95'), named(202602, 11, '95'), named(202602, 12, '0')]);

    expect(issueWarningCount(data, null)).toBe(3);
    expect(issueWarningCount(data, 2)).toBe(2);
    expect(issueWarningCount(data, 5)).toBe(0);
  });
});

describe('texts of wrong gas compositions', () => {
  const seed = `${readSeedEnCatalog()}\n${readSeedSql()}`;
  const text = (key: string, lang: string): string =>
    new RegExp(`\\(N'inspector\\.issues\\.composition\\.${key}', N'${lang}', N'((?:[^']|'')*)'`).exec(seed)?.[1] ?? '';
  const placeholders = (value: string): string => [...value.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

  it.each([
    ['sum', 'name,sum'],
    ['sumUnnamed', 'sum'],
    ['empty', 'name'],
    ['emptyUnnamed', ''],
    ['more', 'count'],
    ['correct', ''],
    ['ask', ''],
  ])('%s is there in three languages with its values', (key, values) => {
    for (const lang of ['en', 'ru', 'kz']) {
      expect(text(key, lang), lang).not.toBe('');
      expect(placeholders(text(key, lang)), lang).toBe(values);
    }
  });
});
