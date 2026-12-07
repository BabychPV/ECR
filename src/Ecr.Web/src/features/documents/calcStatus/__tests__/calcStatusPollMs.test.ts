import { describe, expect, it } from 'vitest';
import type { DocumentCalcStatus } from '../calcStatusModel';
import { AwaitRecalcAfterSaveMs, CalcStatusPollMs, CalcStatusStalePollMs, calcStatusPollMs } from '../useDocumentCalcStatus';

/**
 * ✎ integ-issues-stale-header AC-1 (тестер b48 issues-fresh): після правки сервер ставить задачу автоперерахунку не одразу
 * (після проходу формул), а «застарілість» віддає з кешу 4 с — перший `calc-status` після збереження ще «актуально, задач
 * немає». Доти опитування на цьому зупинялось назавжди: задача правки проходила непомітно, Issues/шапка — до F5.
 */
const quiet = { resultsStale: false, activeJobs: [], staleMonths: [] } as unknown as DocumentCalcStatus;
const now = 1_000_000;

describe('calcStatusPollMs', () => {
  it('«актуально» без задач, правки не було — не опитувати', () => {
    expect(calcStatusPollMs(quiet, false, null, now)).toBe(false);
  });

  it('«актуально» без задач, але щойно збережено — опитувати кожні 3 с, доки не мине вікно', () => {
    expect(calcStatusPollMs(quiet, false, now - 1_000, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(quiet, false, now - AwaitRecalcAfterSaveMs + 1, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs(quiet, false, now - AwaitRecalcAfterSaveMs, now)).toBe(false);
  });

  it('задача чи застарілість — як доти', () => {
    const job = { ...quiet, activeJobs: [{ state: 'Queued' }] } as unknown as DocumentCalcStatus;
    expect(calcStatusPollMs(job, false, null, now)).toBe(CalcStatusPollMs);
    expect(calcStatusPollMs({ ...quiet, resultsStale: true }, false, null, now)).toBe(CalcStatusStalePollMs);
    expect(calcStatusPollMs(undefined, true, null, now)).toBe(CalcStatusPollMs);
  });
});
