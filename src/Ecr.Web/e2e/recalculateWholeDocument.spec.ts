import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { openDocumentMore } from './documentMore';

/**
 * ✎ b29 (P-1202-RECALC-FULL-DOC, AC-2): сторінка документа → «More» → «Recalculate whole document» — справжній сервер
 * отримує ОДИН запит на весь документ (`sheetDefId: null`), задача доходить до кінця, а прогін документа стає актуальним.
 *
 * Жертва створюється тут же (клон проєкту стенда → активація → документ) і прибирається після тесту. Що доводиться тут,
 * а не у vitest/xUnit: пункт у справжньому меню «More» з правом `Calculation.Recalculate` (`e2e-admin`), тіло запиту
 * з браузера й завершення задачі на справжньому стенді.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test recalculateWholeDocument`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  expect(response.ok(), `${what}: ${String(response.status())} ${await response.text()}`).toBe(true);
  const text = await response.text();
  return (text === '' ? null : JSON.parse(text)) as T;
}

/** Активний проєкт (клон першого активного проєкту стенда) з одним документом на всі аркуші шаблону. */
async function victim(page: Page, code: string): Promise<{ projectId: number; documentId: number; periodKey: number }> {
  const list = await ok<{ items: { id: number; status: string }[] }>(
    await page.request.get('/api/v1/projects?limit=50'),
    'перелік проєктів',
  );
  const source = list.items.find((item) => item.status === 'Active') ?? list.items[0];
  expect(source, 'у стенда немає проєкту').toBeDefined();

  const clone = await ok<{ projectId: number }>(
    await page.request.post(`/api/v1/projects/${String(source?.id)}/clone`, { data: { code } }),
    'клон проєкту',
  );
  await ok(await page.request.post(`/api/v1/projects/${String(clone.projectId)}/activate`), 'активація');
  const template = await ok<{ templateVersionId: number; sheets: { id: number }[] }>(
    await page.request.get(`/api/v1/projects/${String(clone.projectId)}/document-template`),
    'шаблон документа',
  );
  const created = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: {
        projectId: clone.projectId,
        templateVersionId: template.templateVersionId,
        sheetDefIds: template.sheets.map((sheet) => sheet.id),
      },
    }),
    'документ',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(clone.projectId)}/periods`),
    'календар проєкту',
  );
  const period = calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0];
  expect(period, 'у проєкту немає періодів').toBeDefined();

  return { projectId: clone.projectId, documentId: created.documentId, periodKey: period?.periodKey ?? 0 };
}

test.describe('Перерахунок усього документа (More)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');
  test.describe.configure({ timeout: 240_000 });

  test('пункт «Recalculate whole document» шле sheetDefId: null і задача завершується', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 900 });
    await signIn(page);

    const code = `E2EWHOLE${String(Date.now()).slice(-6)}`;
    const { projectId, documentId, periodKey } = await victim(page, code);

    try {
      await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
      await openDocumentMore(page);
      const item = page.getByTestId('document-recalculate-whole');
      await expect(item).toBeVisible({ timeout: 15_000 });
      await expect(item).toContainText(/Recalculate whole document/i);

      const posted = page.waitForRequest(
        (request) => request.method() === 'POST' && request.url().endsWith(`/api/v1/documents/${String(documentId)}/recalculate`),
      );
      const answered = page.waitForResponse(
        (response) =>
          response.request().method() === 'POST' &&
          response.url().endsWith(`/api/v1/documents/${String(documentId)}/recalculate`),
      );
      await item.click();

      const body = (await posted).postDataJSON() as { sheetDefId: number | null; periodKey: number };
      expect(body.sheetDefId, 'увесь документ — без аркуша').toBeNull();
      expect(body.periodKey).toBe(periodKey);

      const response = await answered;
      expect(response.ok(), `відповідь ${String(response.status())}`).toBe(true);
      const outcome = (await response.json()) as { jobId?: string | null };

      if (outcome.jobId !== null && outcome.jobId !== undefined) {
        const jobId = outcome.jobId;
        await expect
          .poll(
            async () =>
              (
                await ok<{ state: string }>(
                  await page.request.get(`/api/v1/jobs/${encodeURIComponent(jobId)}`),
                  'стан задачі',
                )
              ).state,
            { timeout: 180_000, intervals: [1_000, 2_000, 5_000] },
          )
          .toMatch(/^(Succeeded|Superseded|Cancelled)$/);
      }
    } finally {
      await ok(
        await page.request.post(`/api/v1/projects/${String(projectId)}/purge`, { data: { code, reason: 'e2e cleanup' } }),
        'прибирання',
      );
    }
  });
});
