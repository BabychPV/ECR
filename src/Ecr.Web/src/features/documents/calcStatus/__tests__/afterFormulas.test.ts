import { describe, expect, it } from 'vitest';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';
import { afterFormulasOf, onlyOtherMonths, type CalcActiveJob, type DocumentCalcStatus } from '../calcStatusModel';

const March = 202603;
const job = (month: number | null, over: Partial<CalcActiveJob> = {}): CalcActiveJob => ({
  jobId: 'j', state: 'Running', kind: 'auto', percent: 0, queuePosition: null, estimatedStartAt: null, stepDone: null, stepTotal: null,
  currentPeriodKey: month, queuedAt: null, startedAt: null, own: false, startedByDisplayName: null, ...over,
});
const status = (jobs: CalcActiveJob[], over: Partial<DocumentCalcStatus> = {}): DocumentCalcStatus => ({
  documentId: 1, periodKey: March, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null, staleMonths: [],
  activeJobs: jobs, calculatedAt: null, lastFailure: null, ...over,
});

describe('F80: only other months are left', () => {
  it.each([
    ['another month', [job(202604)], true],
    ['this month too', [job(202604), job(March, { state: 'Queued' })], false],
    ['a job that does not say its month', [job(202604), job(null)], false],
    ['a year run with more months to go', [job(202604, { stepDone: 3, stepTotal: 12 })], false],
    ['a year run in its last month', [job(202612, { stepDone: 11, stepTotal: 12 })], true],
    ['no job', [], false],
    ['the formulas of an edit in another month: they reach this one too', [job(202604, { kind: 'formulas' })], false],
    ['the same beside a run of another month', [job(202604), job(202604, { kind: 'formulas' })], false],
  ])('%s', (_, jobs, expected) => {
    expect(onlyOtherMonths(jobs, March)).toBe(expected);
  });

  it('a page with the whole year shows the other months as well', () => {
    expect(afterFormulasOf(status([job(202604)]), March, true, false)).toBe('otherMonths');
    expect(afterFormulasOf(status([job(202604)], { year: 2026 }), March, true, false)).toBe('calculating');
  });
});

describe('F80: «Recalculated» is said only by an answer that knows it', () => {
  it.each([
    ['no answer yet', undefined, true, true, 'checking'],
    ['no answer and nobody asks', undefined, true, false, 'unread'],
    ['an answer from before the end of the formulas', status([]), false, true, 'checking'],
    ['the same, the new one could not be read', status([]), false, false, 'unread'],
    ['a job in an old answer is still a job', status([job(March)]), false, false, 'calculating'],
    ['a limited reader is not told about staleness', status([], { resultsStale: null }), true, false, 'done'],
    ['nothing is left', status([]), true, false, 'done'],
  ] as const)('%s', (_, server, known, reading, expected) => {
    expect(afterFormulasOf(server, March, known, reading)).toBe(expected);
  });
});

describe('F199: a calculation owed without a job', () => {
  const owed = job(null, { jobId: 'owed', kind: 'owed', state: 'Queued' });
  it.each([
    ['alone: it is still to come, nothing is being calculated', status([owed]), true, false, 'owed'],
    ['the results are out of date: that is what to act on', status([owed], { resultsStale: true }), true, false, 'stale'],
    ['beside a run', status([owed, job(March)]), true, false, 'calculating'],
    ['an answer from before the end of the formulas', status([owed]), false, true, 'checking'],
  ] as const)('%s', (_, server, known, reading, expected) => {
    expect(afterFormulasOf(server, March, known, reading)).toBe(expected);
  });
});

describe('F80: the texts', () => {
  const seed = `${readSeedEnCatalog()}\n${readSeedSql()}`;
  const keys = [
    'grid.formulasReady.calculating', 'grid.formulasReady.otherMonths', 'grid.formulasReady.failed', 'grid.formulasReady.stale',
    'grid.formulasReady.unread', 'document.head.waitOtherMonths', 'document.notices.submitWaitsOtherMonths',
  ];
  it.each(keys.flatMap((key) => ['en', 'ru', 'kz'].map((lang) => [key, lang])))('%s %s', (key, lang) => {
    expect(seed).toContain(`(N'${String(key)}', N'${String(lang)}', N'`);
  });
});
