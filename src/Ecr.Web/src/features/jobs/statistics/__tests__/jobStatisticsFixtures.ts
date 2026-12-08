import type { JobStatistics, JobStatisticsGroup, JobStatisticsTotals } from '../jobStatisticsModel';

/** Показники періоду; тест перекриває лише те, про що він. */
export function totals(over: Partial<JobStatisticsTotals> = {}): JobStatisticsTotals {
  return { runs: 40, totalMs: 1_200_000, medianMs: 12_000, p95Ms: 90_000, maxMs: 300_000, avgWaitMs: 4_000, failed: 0, failedMs: 0, cancelled: 0, ...over };
}

export function group(over: Partial<JobStatisticsGroup> = {}): JobStatisticsGroup {
  return {
    key: 'Ecr.Application.Ports.IExcelExportJob',
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    kind: null,
    projectId: null,
    projectCode: null,
    documentId: null,
    documentKey: null,
    documentNameL10n: null,
    userId: null,
    userDisplayName: null,
    runs: 10,
    totalMs: 200_000,
    medianMs: 15_000,
    p95Ms: 40_000,
    maxMs: 60_000,
    failed: 0,
    previousRuns: 10,
    previousP95Ms: 38_000,
    ...over,
  };
}

/**
 * Тиждень 30.11–06.12.2026 (місцевий час): перерахунок документів сповільнився вдвічі, у вівторок о 10-й задачі чекали
 * в черзі 3 хв, два запуски впали й забрали 2 хв.
 *
 * ⚠ Моменти годин — `Date` місцевого часу, переведені в ISO: тест не залежить від часового поясу машини.
 */
export function weekStatistics(over: Partial<JobStatistics> = {}): JobStatistics {
  return {
    from: new Date(2026, 10, 30).toISOString(),
    to: new Date(2026, 11, 7).toISOString(),
    compareFrom: new Date(2026, 10, 23).toISOString(),
    groupBy: 'type',
    truncated: false,
    totals: totals({ failed: 2, failedMs: 120_000 }),
    previous: totals({ runs: 32, totalMs: 900_000, p95Ms: 60_000, avgWaitMs: 2_000 }),
    groups: [
      group({ key: 'recalc:document', jobCode: 'Ecr.Application.Ports.IRecalculationJob', kind: 'documentRecalculation', runs: 28, totalMs: 900_000, p95Ms: 90_000, maxMs: 300_000, failed: 2, previousRuns: 20, previousP95Ms: 45_000 }),
      group(),
      group({ key: 'Ecr.Application.Ports.ISourceSyncJob', jobCode: 'Ecr.Application.Ports.ISourceSyncJob', runs: 2, totalMs: 100_000, previousRuns: 0, previousP95Ms: null }),
    ],
    groupCount: 3,
    slowest: [
      {
        jobId: 'IRecalculationJob#42',
        jobCode: 'Ecr.Application.Ports.IRecalculationJob',
        kind: 'documentRecalculation',
        state: 'Succeeded',
        startedAt: new Date(2026, 11, 1, 10, 5).toISOString(),
        durationMs: 300_000,
        typicalMs: 15_000,
        projectId: 7,
        projectCode: 'LAND-2026',
        documentId: 42,
        documentKey: 'DOC-42',
        documentNameL10n: null,
        userId: 3,
        createdByDisplayName: 'D. Akhmetova',
      },
    ],
    hours: [
      { start: new Date(2026, 11, 1, 10).toISOString(), busyMs: 1_800_000, runs: 20, maxWaitMs: 180_000 },
      { start: new Date(2026, 11, 3, 14).toISOString(), busyMs: 600_000, runs: 8, maxWaitMs: 0 },
    ],
    ...over,
  };
}

/** Заглушка сервера статистики: запам'ятовує адреси, віддає одну й ту саму відповідь; журнал задач — порожній. */
export function statisticsFetch(body: JobStatistics, requested: string[]): (input: RequestInfo | URL) => Promise<Response> {
  return (input) => {
    const url = String(input);

    if (url.includes('/api/v1/jobs/statistics')) {
      requested.push(url);

      return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }

    if (url.includes('/api/v1/jobs?') || url.endsWith('/api/v1/jobs')) {
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }

    return Promise.resolve(new Response(JSON.stringify(null), { status: 404 }));
  };
}
