import { expect, test, type Page } from '@playwright/test';

/**
 * fx-doc-list-year-issue-counts: in the list of a YEAR the number in the column Issues, the counter «With issues» above it and the
 * Issues button of the document itself agree. A real stand (`tools/e2e-stand.ps1`), no substituted answers: the document is checked
 * first, so that it has a saved check whatever the other specs did before.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Year = PeriodKey === '' ? '' : PeriodKey.slice(0, 4);

interface Row {
  readonly id: number;
  readonly businessKey: string;
  readonly errorCount: number | null;
  readonly warningCount: number | null;
  readonly issuesAtLeast?: boolean | null;
}

test.describe('documentsYearIssues: issues of the year in the list', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand, nothing to check. Stand: tools/e2e-stand.ps1.');

  test('documentsYearIssues: list = counter above it = button of the document', async ({ page }) => {
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page, Operator.user, Operator.password);

    const first = (await yearRows(page))[0];
    expect(first, 'the stand has no documents in the year').toBeDefined();
    const id = first!.id;
    const checked = await page.request.post(`/api/v1/documents/${String(id)}/validate`, {
      headers: await xsrf(page),
      data: { periodKey: Number(PeriodKey) },
    });
    expect(checked.status(), 'the check was refused').toBe(200);

    const rows = await yearRows(page);
    const total = (row: Row): number | null => (row.errorCount === null ? null : row.errorCount + (row.warningCount ?? 0));
    const own = rows.find((row) => row.id === id)!;
    expect(total(own), 'a checked document has no number in the year list').not.toBeNull();

    await page.goto(`/?year=${Year}`);
    const cell = page.locator(`[data-document-row="${own.businessKey}"] td[data-column="issues"]`);
    await expect(cell).toHaveAttribute('data-document-issues', String(total(own)), { timeout: 30_000 });
    const counter = page.locator('[data-summary-counter="withIssues"]');
    await expect(counter).toBeVisible({ timeout: 30_000 });
    const shown = Number(((await counter.innerText()).match(/\d+/) ?? ['-1'])[0]);
    expect(shown, '«With issues» ≠ rows with issues').toBe(rows.filter((row) => (total(row) ?? 0) > 0).length);
    await test.info().attach('documentsYearIssues-list-1366', { body: await page.screenshot(), contentType: 'image/png' });

    // A document that reads a source document has more in its panel than the list can count: its number is «at least».
    if (own.issuesAtLeast === true) return;

    // The document has one checked month at least; its button counts that month (monthly layout) or the whole year (yearly layout).
    const month = await monthRow(page, id);
    const yearly = (own as Row & { readonly templateLayout?: string | null }).templateLayout === 'YearWithMonthColumns';
    await page.goto(`/documents/${String(id)}?periodKey=${PeriodKey}`);
    await expect(page.locator('[data-inspector-issues]'), 'the button of the document ≠ the list').toHaveAttribute(
      'data-inspector-issues',
      String(total(yearly ? own : month)),
      { timeout: 60_000 },
    );
    await test.info().attach('documentsYearIssues-document-1366', { body: await page.screenshot(), contentType: 'image/png' });
  });
});

async function yearRows(page: Page): Promise<Row[]> {
  const response = await page.request.get(`/api/v1/documents?year=${Year}&limit=200`);
  expect(response.status()).toBe(200);
  const body = (await response.json()) as { items: Row[]; nextCursor: string | null };
  expect(body.nextCursor, 'the stand has more than one page of documents').toBeNull();
  return body.items;
}

async function monthRow(page: Page, id: number): Promise<Row> {
  const response = await page.request.get(`/api/v1/documents?periodKey=${PeriodKey}&limit=200`);
  expect(response.status()).toBe(200);
  return ((await response.json()) as { items: Row[] }).items.find((row) => row.id === id)!;
}

async function xsrf(page: Page): Promise<Record<string, string>> {
  const token = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value;
  return token === undefined ? {} : { 'X-XSRF-TOKEN': decodeURIComponent(token) };
}

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page did not render').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
