import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';
import { openDocumentMore } from './documentMore';

/**
 * ✎ 29.11 (document-purge): видалення ДОКУМЕНТА з даними через інтерфейс — сторінка документа → «More» →
 * «Delete document with data…» → перегляд, причина, ТОЧНИЙ ключ → документа немає (404), сусідній документ того самого
 * проєкту і сам проєкт лишились.
 *
 * Жертва створюється тут же: клон проєкту стенда → активація → два документи. Що доводиться тут, а не у vitest/xUnit:
 * справжній сервер із правом SystemAdministrator (`e2e-admin` має `Project.DeleteWithData`), пункт у справжньому меню
 * «More», навігація після успіху і контраст діалогу в обох темах.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test documentPurge`.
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

interface Victim {
  readonly projectId: number;
  readonly documentId: number;
  readonly siblingId: number;
  readonly periodKey: number;
}

/** Активний проєкт (клон першого проєкту стенда) з двома документами. */
async function victim(page: Page, code: string): Promise<Victim> {
  const list = await ok<{ items: { id: number; code: string; status: string }[] }>(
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
  const create = async (what: string): Promise<number> =>
    (
      await ok<{ documentId: number }>(
        await page.request.post('/api/v1/documents', {
          data: {
            projectId: clone.projectId,
            templateVersionId: template.templateVersionId,
            sheetDefIds: template.sheets.map((sheet) => sheet.id),
          },
        }),
        what,
      )
    ).documentId;
  const documentId = await create('документ');
  const siblingId = await create('сусідній документ');

  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(clone.projectId)}/periods`),
    'календар проєкту',
  );
  const period = calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0];
  expect(period, 'у проєкту немає періодів').toBeDefined();

  return { projectId: clone.projectId, documentId, siblingId, periodKey: period?.periodKey ?? 0 };
}

test.describe('Видалення документа з даними (More)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');
  test.describe.configure({ timeout: 180_000 });

  for (const scheme of ['light', 'dark'] as const) {
    test(`документ видаляється після ключа й причини, сусід і проєкт лишаються · ${scheme}`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: scheme });
      await page.setViewportSize({ width: 1280, height: 900 });
      await signIn(page);

      const code = `E2EDPURGE${scheme.toUpperCase()}${String(Date.now()).slice(-6)}`;
      const { projectId, documentId, siblingId, periodKey } = await victim(page, code);
      const card = await ok<{ businessKey: string }>(await page.request.get(`/api/v1/documents/${String(documentId)}`), 'картка');

      await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
      await openDocumentMore(page);
      await page.getByRole('menuitem', { name: /Delete document with data/i }).click();

      const dialog = page.getByRole('dialog');
      await expect(dialog).toBeVisible({ timeout: 15_000 });
      await expect(dialog.locator('[data-purge-counts]')).toBeVisible({ timeout: 30_000 });
      await expect(dialog.locator('[data-purge-irreversible]')).toContainText(code);

      const confirm = dialog.getByRole('button', { name: /Delete permanently/i });
      await expect(confirm).toBeDisabled();
      await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: тестовий документ');
      await dialog.getByRole('textbox', { name: /Type the document key/i }).fill(card.businessKey.toLowerCase());
      await expect(confirm).toBeDisabled();
      await dialog.getByRole('textbox', { name: /Type the document key/i }).fill(card.businessKey);
      await expect(confirm).toBeEnabled();

      expect(await axeViolations(page, 'color-contrast', '[role="dialog"]')).toEqual([]);
      await page.screenshot({ path: `test-results/document-purge-dialog-${scheme}.png` });

      await confirm.click();
      await page.waitForURL((url) => url.pathname === '/', { timeout: 30_000 });

      expect((await page.request.get(`/api/v1/documents/${String(documentId)}`)).status(), 'документ лишився').toBe(404);
      expect((await page.request.get(`/api/v1/documents/${String(siblingId)}`)).status(), 'сусіда видалено').toBe(200);
      const projects = await ok<{ items: { id: number }[] }>(await page.request.get('/api/v1/projects?limit=100'), 'перелік');
      expect(projects.items.some((item) => item.id === projectId), 'проєкт зник').toBe(true);

      // Прибрати за собою: проєкт-жертву з сусідом.
      await ok(await page.request.post(`/api/v1/projects/${String(projectId)}/purge`, { data: { code, reason: 'e2e cleanup' } }), 'прибирання');
    });
  }
});
