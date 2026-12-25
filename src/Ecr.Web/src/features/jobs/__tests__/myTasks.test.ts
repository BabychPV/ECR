import { describe, expect, it } from 'vitest';
import { myTasksUrl, MyTasksLimit } from '@/features/jobs/api';
import { MyTasksActivePollMs, MyTasksIdlePollMs, myTasksPollMs } from '@/features/jobs/useMyTasks';
import type { JobSummary } from '@/api/types';
import {
  ActiveJobStates,
  activeJobCount,
  isActiveJob,
  isShownInMyTasks,
  myTaskIssuesHref,
  myTaskMessage,
} from '@/features/jobs/myTasks';
import { jobDocumentName } from '@/features/jobs/JobFacts';

/**
 * Counter of the "My tasks" badge (`UI-07`, `UX-09`).
 *
 * ⛔ Mutation proof. Replace the filter in `activeJobCount` with `list.length` — and the
 * very first case below turns red: the set has three tasks, one active.
 * This very mutation describes the defect for which the counter was extracted separately:
 * a "3" badge above a list where everything finished long ago reports an untruth.
 */

function job(state: string): JobSummary {
  return {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: `IExcelExportJob#${state}`,
    percent: 0,
    startedAt: '2026-09-22T10:00:00Z',
    state,
    updatedAt: '2026-09-22T10:00:00Z',
  } as JobSummary;
}

describe('activeJobCount', () => {
  it('рахує лише Queued/Running, а не довжину переліку', () => {
    const list = [job('Succeeded'), job('Running'), job('Failed')];

    expect(activeJobCount(list)).toBe(1);
    expect(list).toHaveLength(3);
  });

  it('перелік іще не приїхав — нуль, а не блимання позначки', () => {
    expect(activeJobCount(undefined)).toBe(0);
  });

  it.each([
    ['Queued', true],
    ['Running', true],
    ['Succeeded', false],
    ['Failed', false],
    ['Cancelled', false],
    // ⚠ `state` reaches the client as a plain `string` (`schema.d.ts`), so
    // an unknown value must be NOT active: a badge that counts states the
    // client does not understand would never go out.
    ['Unavailable', false],
  ])('стан %s: активний = %s', (state, expected) => {
    expect(isActiveJob(state)).toBe(expected);
  });

  it('перелік активних станів — рівно два, як у CancelJobHandler.Active', () => {
    expect([...ActiveJobStates].sort()).toEqual(['Queued', 'Running']);
  });
});

describe('F-27: що і як показує «My tasks»', () => {
  const base = {
    jobId: 'x',
    percent: 100,
    startedAt: '2026-09-22T10:00:00Z',
    updatedAt: '2026-09-22T10:00:00Z',
  };

  it('успішний перерахунок формул не показується, провалений і активний — так', () => {
    const recalc = (state: string): JobSummary =>
      ({ ...base, jobCode: 'Ecr.Application.Ports.IFormulaRecalculationJob', state }) as JobSummary;

    // ⛔ Mutation: `isShownInMyTasks` always returns `true` — the first expression is red.
    expect(isShownInMyTasks(recalc('Succeeded'))).toBe(false);
    expect(isShownInMyTasks(recalc('Failed'))).toBe(true);
    expect(isShownInMyTasks(recalc('Running'))).toBe(true);
    expect(isShownInMyTasks(job('Succeeded'))).toBe(true);
  });

  it('ідентифікатор файлу експорту замінено людським текстом, решта повідомлень — як є', () => {
    const exported = {
      ...job('Succeeded'),
      message: '3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09',
    } as JobSummary;

    // ⛔ Mutation: return `job.message` as is — here is the hex.
    expect(myTaskMessage(exported)).toBe('⟦jobs.exportReady⟧');
    expect(myTaskMessage({ ...exported, message: 'Exporting sheet 2 of 5' } as JobSummary)).toBe(
      'Exporting sheet 2 of 5',
    );
    expect(myTaskMessage({ ...exported, message: null } as JobSummary)).toBeNull();

    // The same hex in a NON-export — not our case, stays as is.
    expect(
      myTaskMessage({ ...exported, jobCode: 'Ecr.Application.Ports.IExcelImportJob' } as JobSummary),
    ).toBe('3f1c0b0e9a2d4c6e8b7a5f4d3c2b1a09');
  });
});

/**
 * P2-05: the header drawer asks not for 50 rows but for `MyTasksLimit`, and a running cascading formula recalculation
 * (queued on every autosave) does not hold the 3-second pace.
 *
 * ⛔ Mutation proofs: remove `limit` from `myTasksUrl` — the first test fails; return `activeJobCount` into
 * `myTasksPollMs` — the second one fails.
 */
describe('P2-05: навантаження шапки', () => {
  const recalc = (state: string): JobSummary =>
    ({ ...job(state), jobCode: 'Ecr.Application.Ports.IFormulaRecalculationJob' }) as JobSummary;

  it('адреса несе limit: на одну більше, ніж показано', () => {
    expect(myTasksUrl()).toBe(`/api/v1/jobs?mine=true&hideRoutine=true&hideChildren=true&limit=${String(MyTasksLimit + 1)}`);
    expect(MyTasksLimit).toBeLessThan(50);
  });

  it('лише перерахунок формул у роботі — повільний темп; експорт у роботі — швидкий', () => {
    expect(myTasksPollMs([recalc('Running'), recalc('Queued')])).toBe(MyTasksIdlePollMs);
    expect(myTasksPollMs([recalc('Running'), job('Running')])).toBe(MyTasksActivePollMs);
    expect(myTasksPollMs(undefined)).toBe(MyTasksIdlePollMs);
  });

  it('бейдж на кнопці і далі рахує працюючий перерахунок', () => {
    expect(activeJobCount([recalc('Running')])).toBe(1);
  });
});

describe('AC-6: шлях до Issues документа', () => {
  it('лише для документної задачі «з проблемами»', () => {
    expect(myTaskIssuesHref({ documentId: 96, effectiveState: 'SucceededWithIssues' })).toBe('/documents/96?panel=issues');
    expect(myTaskIssuesHref({ documentId: 96, effectiveState: null })).toBeNull();
    expect(myTaskIssuesHref({ documentId: 96, effectiveState: 'SucceededWithErrors' })).toBeNull();
    expect(myTaskIssuesHref({ documentId: null, effectiveState: 'SucceededWithIssues' })).toBeNull();
  });
});

describe('AC-7: ім’я документа задачі', () => {
  it('назва → ключ → «Document N»; без документа — null', () => {
    expect(jobDocumentName({ documentId: 96, documentKey: 'P1-V9-0001', documentNameL10n: { values: { en: 'Land' } } })).toBe(
      'Land',
    );
    expect(jobDocumentName({ documentId: 96, documentKey: 'P1-V9-0001', documentNameL10n: null })).toBe('P1-V9-0001');
    expect(jobDocumentName({ documentId: 96 })).toBe('⟦audit.documentGone (id=96)⟧');
    expect(jobDocumentName({ documentId: null, documentKey: 'P1-V9-0001' })).toBeNull();
  });
});
