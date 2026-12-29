import { describe, expect, it } from 'vitest';
import type { DocumentCalcStatus } from '../calcStatusModel';
import { EcrApiError } from '@/api/client';
import { AwaitRecalcAfterSaveMs, CalcStatusActivePollMs, CalcStatusIdlePollMs, CalcStatusPollMs, FastAwaitAfterSaveMs, CalcStatusStalePollMs, calcStatusPollMs, isGone } from '../useDocumentCalcStatus';

/**
 * ✎ integ-issues-stale-header AC-1 (тестер b48 issues-fresh): після правки сервер ставить задачу автоперерахунку не одразу
 * (після проходу формул), а «застарілість» віддає з кешу 4 с — перший `calc-status` після збереження ще «актуально, задач
 * немає». Доти опитування на цьому зупинялось назавжди: задача правки проходила непомітно, Issues/шапка — до F5.
 */
const quiet = { resultsStale: false, activeJobs: [], staleMonths: [] } as unknown as DocumentCalcStatus;
const now = 1_000_000;

describe('calcStatusPollMs', () => {
  it('G17: up to date, no jobs, no edit here - once in two minutes, somebody else may change a number; no answer yet - no question', () => {
    expect(CalcStatusIdlePollMs).toBe(120_000);
    expect(calcStatusPollMs(quiet, false, null, now)).toBe(CalcStatusIdlePollMs);
    expect(calcStatusPollMs(undefined, false, null, now)).toBe(false);
  });

  it('«актуально» без задач, але щойно збережено — щосекунди перші 10 с, далі кожні 3 с, доки не мине вікно', () => {
    expect(calcStatusPollMs(quiet, false, now - 1_000, now)).toBe(CalcStatusActivePollMs);
    expect(calcStatusPollMs(quiet, false, now - FastAwaitAfterSaveMs + 1, now)).toBe(CalcStatusActivePollMs);
    expect(calcStatusPollMs(quiet, false, now - FastAwaitAfterSaveMs, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(quiet, false, now - AwaitRecalcAfterSaveMs + 1, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(quiet, false, now - AwaitRecalcAfterSaveMs, now)).toBe(CalcStatusIdlePollMs);
  });

  it('AC-1: задачу після цього збереження вже бачили — вікно очікування закрите; після НОВОГО збереження відкривається знову', () => {
    expect(calcStatusPollMs(quiet, false, now - 1_000, now, now - 1_000)).toBe(CalcStatusIdlePollMs);
    expect(calcStatusPollMs(quiet, false, now - 500, now, now - 1_000)).toBe(CalcStatusActivePollMs);
  });

  it('AC-1: документ без жодного прогону (calculatedAt = null) — вікна очікування немає', () => {
    const never = { ...quiet, calculatedAt: null } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(never, false, now - 1_000, now)).toBe(CalcStatusIdlePollMs);
    expect(calcStatusPollMs({ ...never, activeJobs: [{ state: 'Queued' }] } as unknown as DocumentCalcStatus, false, now - 1_000, now)).toBe(CalcStatusActivePollMs);
  });

  it('a run is asked about every second only just after an edit; a longer one, a later one and somebody else\'s - every 3 s', () => {
    const run = { ...quiet, activeJobs: [{ state: 'Running' }] } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(run, false, now - FastAwaitAfterSaveMs + 1, now)).toBe(CalcStatusActivePollMs);
    expect(calcStatusPollMs(run, false, now - FastAwaitAfterSaveMs, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(run, false, now - 600_000, now, now - 600_000)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(run, false, null, now)).toBe(CalcStatusPollMs);
    // Somebody has pressed "Recalculate" here, or asked the source for its newest values, and waits for it.
    expect(calcStatusPollMs({ ...quiet, sourceRefresh: { state: 'Reading' } } as unknown as DocumentCalcStatus, false, null, now)).toBe(CalcStatusActivePollMs);
    expect(calcStatusPollMs(run, true, null, now)).toBe(CalcStatusActivePollMs);
  });

  it('F199: a calculation owed without a job is asked about every 15 s, not every 3 s for hours; a real job beside it as before', () => {
    const owed = { ...quiet, activeJobs: [{ jobId: 'owed', kind: 'owed', state: 'Queued' }] } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(owed, false, null, now)).toBe(CalcStatusStalePollMs);
    expect(calcStatusPollMs(owed, false, now - AwaitRecalcAfterSaveMs, now)).toBe(CalcStatusStalePollMs);
    expect(calcStatusPollMs(owed, false, now - 1_000, now)).toBe(CalcStatusActivePollMs);
    const both = { ...quiet, activeJobs: [...owed.activeJobs, { jobId: 'a', kind: 'auto', state: 'Queued' }] } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(both, false, null, now)).toBe(CalcStatusPollMs);
  });

  it('задача чи застарілість — як доти', () => {
    const job = { ...quiet, activeJobs: [{ state: 'Queued' }] } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(job, false, null, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs({ ...quiet, resultsStale: true }, false, null, now)).toBe(CalcStatusStalePollMs);
    expect(calcStatusPollMs(undefined, true, null, now)).toBe(CalcStatusActivePollMs);
  });
});

describe('isGone (ux-tester-b48-meds AC-5)', () => {
  it('404 від сервера - документа немає, опитувати не треба; інші відмови й не-помилки - ні', () => {
    expect(isGone(new EcrApiError({ type: 'about:blank', title: 'Not found', status: 404, errorCode: 'ECR-DOC-0404', correlationId: 'c' }))).toBe(true);
    expect(isGone(new EcrApiError({ type: 'about:blank', title: 'Busy', status: 503, errorCode: 'ECR-SYS-0503', correlationId: 'c' }))).toBe(false);
    expect(isGone(new Error('x'))).toBe(false);
    expect(isGone(null)).toBe(false);
  });
});
