import { expect, type APIRequestContext } from '@playwright/test';

/**
 * ✎ b48 (флейк ECR-SUB-4221): правка/перейменування/новий рядок ставлять тихий автоперерахунок із затримкою (~20 с), і
 * сервер до його кінця відмовляє Submit. Тест чекає стан сервера (`GET …/calc-status`: немає активних задач і результати
 * не застарілі), а не вгадує паузу. Один хелпер на всі spec-и, що подають одразу після запису (до liveStatus.spec.ts:256).
 */
export async function waitCalcIdle(
  request: APIRequestContext,
  documentId: number | string,
  periodKey: number | string,
  timeout = 90_000,
): Promise<void> {
  await expect
    .poll(
      async () => {
        const status = await request.get(`/api/v1/documents/${String(documentId)}/calc-status?periodKey=${String(periodKey)}`);
        if (!status.ok()) return `calc-status ${String(status.status())}`;
        const body = (await status.json()) as { activeJobs?: unknown[]; resultsStale?: boolean | null };

        return (body.activeJobs?.length ?? 0) === 0 && body.resultsStale !== true ? 'idle' : 'pending';
      },
      { message: `перерахунок документа ${String(documentId)} не завершився за ${String(timeout / 1000)} с`, timeout, intervals: [1_000, 2_000, 3_000] },
    )
    .toBe('idle');
}
