import { expect, test, type Page, type Route } from '@playwright/test';

/**
 * The job list at 1366 px with more jobs than one page: the total is shown, "Load more" brings the next page from the
 * place of the last job, and the page has no sideways scroll. The list and its number are answered here (a stand has no
 * hundred failed jobs); sign-in, the screen and its texts are the stand's.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page did not render').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** 70 failed jobs, newest first. */
const failures = Array.from({ length: 70 }, (_, i) => ({
  jobId: `recalc-document-${String(1000 + i)}#e2e`,
  jobCode: 'Ecr.Application.Ports.IRecalculationJob',
  state: 'Failed',
  percent: 40,
  updatedAt: new Date(Date.UTC(2026, 0, 31) - i * 3_600_000).toISOString(),
  startedAt: new Date(Date.UTC(2026, 0, 31) - i * 3_600_000 - 60_000).toISOString(),
  attempt: 3,
  maxAttempts: 3,
  createdByDisplayName: 'E2E administrator',
  errorCode: 'ECR-JOB-0409',
}));

test.describe('Jobs: the list comes in pages', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  test('total and "Load more" at 1366 px', async ({ page }) => {
    await signIn(page);
    await page.setViewportSize({ width: 1366, height: 768 });

    const asked: string[] = [];
    await page.route(
      (url) => url.pathname.startsWith('/api/v1/jobs') && url.searchParams.get('state') === 'Failed',
      async (route: Route) => {
        const url = new URL(route.request().url());
        if (url.pathname === '/api/v1/jobs/count') return route.fulfill({ json: { total: failures.length } });
        if (url.pathname !== '/api/v1/jobs') return route.fallback();
        asked.push(url.search);
        const beforeId = url.searchParams.get('beforeId');
        const start = beforeId === null ? 0 : failures.findIndex((job) => job.jobId === beforeId) + 1;
        return route.fulfill({ json: failures.slice(start, start + 50) });
      },
    );

    await page.goto('/admin/jobs?state=Failed');
    const rows = page.locator('tbody [data-job-open]');
    await expect(rows).toHaveCount(50, { timeout: 30_000 });
    const footer = page.locator('[data-infinite-footer]');
    const more = page.locator('[data-load-more]');
    await footer.scrollIntoViewIfNeeded();
    await page.screenshot({ path: test.info().outputPath('jobs-list-1366.png'), fullPage: true });

    // The sentinel may have loaded the page on scrolling to it; the button does the same.
    if (await more.isVisible()) await more.click();
    await expect(rows).toHaveCount(70);
    await expect(more).toHaveCount(0);
    await expect(footer).toContainText('70');
    expect(asked.some((search) => search.includes(`beforeId=${encodeURIComponent(failures[49]!.jobId)}`))).toBe(true);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    await page.screenshot({ path: test.info().outputPath('jobs-list-1366-all.png'), fullPage: true });
  });
});
