import { expect, test, type Page } from '@playwright/test';
import { serveWorld, type Language } from './gridWorld';

/**
 * F322: a page is read again when the person comes back to its tab. When that fails, what is on the page and what is being typed stays, and
 * the page says since when its data is. The real pages in a real browser with made-up answers (`gridWorld.ts`): no stand is needed.
 */
test.setTimeout(120_000);

const settings = {
  idleTimeoutMinutes: 30, minIdleTimeoutMinutes: 5, maxIdleTimeoutMinutes: 480, defaultIdleTimeoutMinutes: 30,
  technicalLogRetentionDays: 400, minTechnicalLogRetentionDays: 30, maxTechnicalLogRetentionDays: 36500, defaultTechnicalLogRetentionDays: 400,
  auditRetentionMonths: 120, minAuditRetentionMonths: 120, maxAuditRetentionMonths: 1200, defaultAuditRetentionMonths: 120,
};
const health = {
  status: 'Healthy', totalDurationMs: 12,
  checks: [
    { name: 'db', status: 'Healthy', description: 'The database answers.', durationMs: 4, data: { edition: 'Developer', rcsi: true } },
    { name: 'jobs', status: 'Healthy', description: 'The scheduler is running.', durationMs: 3, data: {} },
  ],
};

async function open(page: Page, path: string, language: Language): Promise<void> {
  await page.setViewportSize({ width: 1366, height: 768 });
  await page.clock.install({ time: new Date(2026, 4, 12, 14, 5) });
  await serveWorld(page, { columns: [], rows: [] }, language, (at) => {
    if (at === '/me') {
      return {
        userId: 1, userName: 'stand', displayName: 'Stand User', language, denies: [], grants: {}, mustChangePassword: false, isSimulation: false,
        simulatedForUserId: null, permissions: ['Security.ManageUsers', 'Security.ManageRoles', 'System.ViewHealth'],
      };
    }

    return at === '/security/session-settings' ? settings : undefined;
  });
  await page.route(/\/health\/(ready|db)$/, (route) => route.fulfill({ json: health }));
  await page.goto(path);
}

/** The server is down for the pages under test; `up()` ends it. */
async function down(page: Page): Promise<() => Promise<void>> {
  const reads = /\/health\/(ready|db)$|\/session-settings$/;
  await page.route(reads, (route) => route.fulfill({
    status: 503, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Service unavailable', status: 503, errorCode: 'ECR-SYS-0503', correlationId: 'e2e-503' }),
  }));

  return () => page.unroute(reads);
}

/** Half a minute later the person comes back to the tab; the reading and its two repeats take some seconds more. */
async function comeBack(page: Page): Promise<void> {
  await page.clock.runFor(31_000);
  await page.evaluate(() => window.dispatchEvent(new Event('visibilitychange')));
  for (let i = 0; i < 5; i += 1) {
    await page.waitForLoadState('networkidle');
    await page.clock.runFor(3_000);
  }
}

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`notReadAgain: a number being typed stays when the page cannot be read again (${language})`, async ({ page }, info) => {
    await open(page, '/admin/security?tab=session', language);
    const field = page.getByTestId('technical-log-retention');
    await field.fill('365');
    await down(page);
    await comeBack(page);

    const notice = page.locator('main [data-not-read-again]').first();
    await expect(notice).toBeVisible();
    await expect(notice.getByRole('alert')).toContainText(/14:05|2:05/);
    await expect(field).toHaveValue(/365/);
    await expect(page.locator('form button[type="submit"]')).toBeDisabled();
    const box = await notice.boundingBox();
    expect(box?.height ?? 999, 'the notice takes little of the page').toBeLessThan(90);
    await page.screenshot({ path: info.outputPath(`session-1366-${language}.png`) });
  });
}

test('notReadAgain: Retry reads the page and the notice goes', async ({ page }) => {
  await open(page, '/admin/security?tab=session', 'en');
  const field = page.getByTestId('technical-log-retention');
  await field.fill('365');
  const up = await down(page);
  await comeBack(page);
  const notice = page.locator('main [data-not-read-again]').first();
  await expect(notice).toBeVisible();

  await up();
  await notice.getByRole('button').click();
  await expect(notice).toHaveCount(0);
  await expect(field).toHaveValue(/365/);
  await expect(page.locator('form button[type="submit"]')).toBeEnabled();
});

test('notReadAgain: an old state of the system is not shown as a present one', async ({ page }, info) => {
  await open(page, '/admin/health', 'en');
  const states = page.locator('main [data-status-state="Healthy"]');
  await expect(states).toHaveCount(3);
  await down(page);
  await comeBack(page);

  await expect(page.locator('[data-old-state="Healthy"]')).toHaveCount(3);
  await expect(states).toHaveCount(0);
  await expect(page.getByText('The scheduler is running.')).toBeVisible();
  await page.screenshot({ path: info.outputPath('health-1366-en.png') });
});
