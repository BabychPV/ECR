import { expect, type APIRequestContext, type APIResponse } from '@playwright/test';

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
        const body = (await status.json()) as {
          activeJobs?: unknown[];
          resultsStale?: boolean | null;
          sourceRefresh?: { state?: string } | null;
        };
        // The newest values of the source are on their way: the server refuses a submission until then.
        const refreshing = body.sourceRefresh != null && body.sourceRefresh.state !== 'Failed';

        return (body.activeJobs?.length ?? 0) === 0 && body.resultsStale !== true && !refreshing ? 'idle' : 'pending';
      },
      { message: `перерахунок документа ${String(documentId)} не завершився за ${String(timeout / 1000)} с`, timeout, intervals: [1_000, 2_000, 3_000] },
    )
    .toBe('idle');
}

/**
 * Whether a refused submission or decision (422) only waits for a recalculation: it changed nothing and may be sent again. ⛔ By the key of the
 * message, not by its words: five specs looked for «recalculated», the text was improved, and all of them stopped waiting (run 51430932400).
 */
export const waitsForRecalculation = (body: string): boolean =>
  /err\.ECR-SUB-4221\.(ownRecalculationPending|projectRecalculationPending|registryRecalculationPending|sourceCascadePending|sourceRefreshPending|publishWaiting|publishFailing|publishSourceFailing|publishNotPrepared|openedMonthFailing|queueFailing|queueSourceFailing)/.test(body);

/**
 * ✎ fx-test-flakes (liveStatus.spec.ts:227, ECR-SUB-4221 «being recalculated» на 9-й секунді): calc-status показує лише
 * перерахунки документа (`activeJobs`) і застарілі результати, а ворота подання (`SourceCascadePendingGate`) дивляться ще й
 * на задачі формул і відкладені автоперерахунки, тож між правкою і постановкою такої задачі `calc-status` уже «idle», а
 * Submit ще відмовляє. Тест чекає САМ стан воріт: повторює Submit, поки відмова — «перерахунок/каскад ще йде»
 * (422 без змін у даних — повтор безпечний), до `timeout`. Будь-яка інша відповідь (204, інша 422, 403…) повертається як є.
 */
export async function submitWhenRecalcDone(
  request: APIRequestContext,
  documentId: number | string,
  data: unknown,
  timeout = 90_000,
): Promise<APIResponse> {
  return postWhenRecalcDone(request, `/api/v1/documents/${String(documentId)}/submit`, data, timeout);
}

/** The same for any decision on a sheet: a refusal that only waits for a recalculation is sent again, every other answer comes back as it is. */
export async function postWhenRecalcDone(request: APIRequestContext, url: string, data: unknown, timeout = 90_000): Promise<APIResponse> {
  const deadline = Date.now() + timeout;
  for (;;) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || Date.now() > deadline) return response;
    if (!waitsForRecalculation(await response.text())) return response;
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
}

