import { expect, test, type Page } from '@playwright/test';
import { openDocumentMore } from './documentMore';
import { createMultiSheetDocument, signIn } from './multiSheet';

/**
 * ✎ fx-live-b87-meds AC-2 / AC-P (тестер b87: «після перерахунку список документів і сторінка документа не вщухають 15 с»):
 * коли задача перерахунку дійшла до кінця, ні сторінка документа, ні перелік документів не роблять фонових запитів.
 *
 * Доказ — мережа браузера: після кінця задачі (стан з сервера) і короткого «дотягування» (2 с) вікно спостереження 15 с
 * не має жодного запиту. ⚠ Єдині дозволені — свідомо повільні опитування оболонки: шухляда «My tasks» у простої (≈30 с, ±20 %,
 * `MyTasksIdlePollMs`) і вікно обслуговування (60 с, `MaintenancePollMs`); решту (calc-status, jobs/{id}, settle, зведення)
 * тест називає в повідомленні про падіння.
 *
 * Два документи з різною кількістю аркушів (AC-U): правило не залежить від форми документа.
 *
 * Запуск: workflow `e2e-stand` з `grep: noPollingAfterRecalc` або `tools/e2e-stand.ps1 -Grep noPollingAfterRecalc`.
 */
const WatchMs = 15_000;
const SettleMs = 2_000;

/** Свідомо повільні фонові опитування оболонки (див. коментар файлу). */
const SlowShellPolls = [/\/api\/v1\/jobs\?mine=true&hideRoutine=true/, /\/api\/v1\/maintenance\/window/];

function watch(page: Page): { stop: () => string[] } {
  const seen: string[] = [];
  const onRequest = (request: { method: () => string; url: () => string }): void => {
    const url = new URL(request.url());
    const label = `${request.method()} ${url.pathname}${url.search}`;
    if (!url.pathname.startsWith('/api/')) return;
    if (SlowShellPolls.some((pattern) => pattern.test(label))) return;
    seen.push(label);
  };
  page.on('request', onRequest);

  return {
    stop: () => {
      page.off('request', onRequest);

      return seen;
    },
  };
}

async function quiet(page: Page, where: string): Promise<void> {
  await page.waitForTimeout(SettleMs);
  const watcher = watch(page);
  await page.waitForTimeout(WatchMs);
  const requests = watcher.stop();
  expect(requests, `${where}: фонові запити після кінця задачі перерахунку`).toEqual([]);
}

test.describe('Без фонового опитування після перерахунку', () => {
  test.describe.configure({ timeout: 300_000 });

  for (const sheets of [1, 3]) {
    test(`документ з ${String(sheets)} аркушем(ами): сторінка документа і перелік документів не опитують сервер`, async ({ page }) => {
      await page.setViewportSize({ width: 1366, height: 900 });
      await signIn(page);
      const created = await createMultiSheetDocument(page, sheets, 1);
      const calendar = await (await page.request.get(`/api/v1/projects/${String(created.projectId)}/periods`)).json() as {
        periods: { periodKey: number; state: string }[];
      };
      const open = calendar.periods.find((item) => item.state === 'Open');
      expect(open, 'у проєкту немає відкритого періоду').toBeDefined();
      const periodKey = open?.periodKey ?? 0;

      try {
        await page.goto(`/documents/${String(created.documentId)}?periodKey=${String(periodKey)}`);
        await openDocumentMore(page);
        const item = page.getByTestId('document-recalculate-whole');
        await expect(item).toBeVisible({ timeout: 15_000 });
        const answered = page.waitForResponse(
          (response) =>
            response.request().method() === 'POST' &&
            response.url().endsWith(`/api/v1/documents/${String(created.documentId)}/recalculate`),
        );
        await item.click();
        const outcome = (await (await answered).json()) as { jobId?: string | null };

        if (outcome.jobId !== null && outcome.jobId !== undefined) {
          const jobId = outcome.jobId;
          await expect
            .poll(
              async () => ((await (await page.request.get(`/api/v1/jobs/${encodeURIComponent(jobId)}`)).json()) as { state: string }).state,
              { timeout: 180_000, intervals: [1_000, 2_000, 5_000] },
            )
            .toMatch(/^(Succeeded|Superseded|Cancelled|Failed)$/);
        }

        // Сторінка документа.
        await quiet(page, 'сторінка документа');

        // Перелік документів: навігація, і той самий рахунок.
        await page.goto('/documents');
        await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
        await quiet(page, 'перелік документів');
      } finally {
        await page.request.post(`/api/v1/projects/${String(created.projectId)}/purge`, {
          data: { code: created.projectCode, reason: 'e2e cleanup' },
        });
      }
    });
  }
});
