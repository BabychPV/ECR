import { expect, test, type Route } from '@playwright/test';
import { openDocumentMore } from './documentMore';

/**
 * F380: a document opened while its project is being moved to another version of the template is filled by itself when the move is over.
 *
 * ⚠ The refusal is HELD IN THE BROWSER: no project of the stand is moved, `page.route` gives the answer of `MigrationMarkerFilter` to every
 * reading under `/documents/{id}` and then lets the readings through to the real server.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

test.beforeAll(() => {
  expect(PeriodKey !== '' && DocumentId !== '', 'no stand: tools/e2e-stand.ps1 sets ECR_E2E_PERIOD and ECR_E2E_DOCUMENT').toBe(true);
});

test('F380: refusals held in the browser - one plain line, few questions, and the page fills without a reload', async ({ page }) => {
  test.setTimeout(120_000);
  const login = await page.request.post('/api/v1/login/local', { data: Admin });
  expect(login.ok(), `login: ${String(login.status())}`).toBe(true);

  const refused: string[] = [];
  const ofDocument = (url: URL): boolean => url.pathname.startsWith(`/api/v1/documents/${DocumentId}`);
  const hold = async (route: Route): Promise<void> => {
    refused.push(route.request().url());
    await route.fulfill({
      status: 409,
      contentType: 'application/problem+json',
      body: JSON.stringify({
        title: 'Conflict', status: 409, errorCode: 'ECR-DOC-4091', correlationId: 'held-in-the-browser',
        messageKey: 'err.ECR-DOC-4091.structureChanging', projectId: '1', documentId: DocumentId,
      }),
    });
  };
  await page.route(ofDocument, hold);

  await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}`);
  const line = page.getByTestId('project-moving');
  await expect(line.first()).toContainText('The project is being moved to a new version of the template', { timeout: 30_000 });
  await expect(page.getByTestId('document-more')).toHaveCount(0);

  // The first burst is over; from here on there is one question per pause (2, 4, 8 s), not one per reading.
  await page.waitForTimeout(1_000);
  const first = refused.length;
  await page.waitForTimeout(8_000);
  const questions = refused.length - first;
  expect(questions, `asked again: ${refused.slice(first).join(', ')}`).toBeGreaterThanOrEqual(1);
  expect(questions, `asked again: ${refused.slice(first).join(', ')}`).toBeLessThanOrEqual(3);
  await expect(line.first()).toBeVisible();

  let loads = 0;
  page.on('load', () => { loads += 1; });
  await page.unroute(ofDocument, hold);

  await expect(page.getByTestId('document-more')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole('tab', { selected: true })).toBeVisible();
  await expect(line).toHaveCount(0);
  await openDocumentMore(page);
  expect(loads, 'the page was reloaded').toBe(0);
});
