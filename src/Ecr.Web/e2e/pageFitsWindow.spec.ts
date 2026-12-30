import { expect, test, type Page } from '@playwright/test';
import { serveWorld } from './gridWorld';
import { signIn } from './multiSheet';
import { Routes } from './routes';

/**
 * F393: with twenty roles the comparison on Security made the whole page wider than the window, and it slid under the side menu. A wide table
 * scrolls in itself; no page is wider than the window, with the menu open or folded.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Widths = [1366, 1600, 1900] as const;

/** How far the page can be scrolled to the right, and what sticks out. */
async function tooWide(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const over = document.documentElement.scrollWidth - document.documentElement.clientWidth;
    if (over <= 0) return [];
    const width = document.documentElement.clientWidth;
    const out = [...document.querySelectorAll('main *')].filter((node) => node.getBoundingClientRect().right > width + 1).slice(0, 3).map((node) => `${node.tagName}.${String(node.getAttribute('class')).slice(0, 60)}`);

    return [`${String(over)} px wider than the window`, ...out];
  });
}

async function foldMenu(page: Page, folded: boolean): Promise<void> {
  const toggle = page.locator('[data-nav-footer] button').first();
  if ((await toggle.getAttribute('aria-expanded')) === String(folded)) await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', String(!folded));
}

async function everyWidth(page: Page, what: string): Promise<void> {
  for (const folded of [false, true]) {
    await foldMenu(page, folded);
    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      await page.waitForTimeout(150);
      expect.soft(await tooWide(page), `${what}, ${String(width)} px, menu ${folded ? 'folded' : 'open'}`).toEqual([]);
    }
  }
}

test('pageFitsWindow: Security compares twenty roles in a table that scrolls in itself', async ({ page }, info) => {
  const permissions = Array.from({ length: 40 }, (_, i) => ({ code: `Area${String(i % 5)}.Right${String(i)}`, group: `Area${String(i % 5)}`, isDangerous: i % 7 === 0, isGranular: false }));
  const roles = Array.from({ length: 20 }, (_, i) => ({ id: i + 1, code: `Role${String(i + 1)}`, nameL10n: { values: { en: `Role number ${String(i + 1)}` } }, isActive: true, isBuiltIn: i < 5, permissions: permissions.filter((_item, j) => (i + j) % 3 === 0).map((item) => item.code), dangerousPermissions: [] }));
  await serveWorld(page, { columns: [], rows: [] }, 'en', (at) => {
    if (at === '/me') return { userId: 1, userName: 'stand', displayName: 'Stand User', language: 'en', permissions: ['Security.View', 'Security.Manage', 'User.View', 'User.Manage', 'Role.Manage', 'Security.ManageRoles', 'Security.ManageUsers'], denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
    if (at === '/roles') return roles;
    if (at === '/permissions') return permissions;
    if (at === '/users') return { items: [], nextCursor: null, totalCount: 0 };

    return undefined;
  });
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.goto('/admin/security?view=compare');
  const box = page.locator('.ecr-sec-matrix-wrap');
  await expect(box.locator('[data-role-column]')).toHaveCount(20, { timeout: 60_000 });
  await page.screenshot({ path: info.outputPath('security-compare-1366.png') });
  await everyWidth(page, 'compare');

  // Scrolled to the far corner, the heading and the names of the rights are where they were.
  await page.setViewportSize({ width: 1366, height: 900 });
  await box.evaluate((node) => { node.scrollLeft = node.scrollWidth; node.scrollTop = 400; });
  await page.screenshot({ path: info.outputPath('security-compare-1366-scrolled.png') });
  const kept = await box.evaluate((node) => {
    const own = node.getBoundingClientRect();
    const corner = node.querySelector('thead .ecr-sec-pm')?.getBoundingClientRect();
    const name = node.querySelector('tbody th.ecr-sec-pm')?.getBoundingClientRect();
    const words = document.createRange();
    words.selectNodeContents(node.querySelector('tbody tr.ecr-sec-dom th') as Element);

    return { moved: node.scrollLeft > 0 && node.scrollTop > 0, left: Math.round((name?.left ?? -999) - own.left), top: Math.round((corner?.top ?? -999) - own.top), area: words.getBoundingClientRect().left > own.left };
  });
  expect(kept).toEqual({ moved: true, left: 1, top: 1, area: true });
});

test('pageFitsWindow: no page of the application is wider than the window', async ({ page }) => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand to look at (tools/e2e-stand.ps1).');
  test.setTimeout(60_000 + Routes.length * 20_000);
  await page.setViewportSize({ width: 1366, height: 900 });
  await signIn(page);
  const more = ['/admin/security?view=compare', '/admin/security?tab=users', '/admin/security?tab=grants', `/?year=${PeriodKey.slice(0, 4)}&view=board`];
  for (const path of [...Routes.map((route) => route.path), ...more]) {
    await page.goto(path);
    await expect(page.locator('main h1, main h2').first(), path).toBeVisible({ timeout: 30_000 });
    await page.waitForLoadState('networkidle', { timeout: 5_000 }).catch(() => undefined);
    await everyWidth(page, path);
  }
});
