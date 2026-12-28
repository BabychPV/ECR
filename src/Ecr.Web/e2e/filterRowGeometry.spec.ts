import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { baselines, unevenFields } from './evenRow';

/**
 * F292 (owner 28.12): the fields of a filter row stand in one line. "Version" stood 2.6 px higher than its neighbours: the description that only
 * a screen reader gets still pushed the field up, and a field with several values was taller than the others.
 */
const Widths = [1366, 1600, 900] as const;

async function checkRow(page: Page, what: string): Promise<void> {
  await expect(page.locator('[data-filter-row] .mantine-Input-input').first(), what).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('[data-version-filter-loading], [data-owner-filter-loading]')).toHaveCount(0);
  await expect.poll(() => unevenFields(page), { message: what, timeout: 5_000 }).toEqual([]);
}

test('filter row geometry: Documents, with and without a project', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  for (const width of Widths) {
    await page.setViewportSize({ width, height: 900 });
    await page.goto('/');
    await expect(page.locator('[data-version-filter]').first()).toBeAttached({ timeout: 30_000 });
    await checkRow(page, `${String(width)}: all projects`);

    await page.locator('[data-document-filters] .mantine-Select-input').first().click();
    await page.getByRole('option').nth(1).click();
    await expect(page).toHaveURL(/project/i);
    await expect(page.locator('[data-version-filter]').first()).toBeAttached({ timeout: 30_000 });
    await checkRow(page, `${String(width)}: one project`);
  }
});

test('filter row geometry: the counters of Documents stand on one baseline', async ({ page }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1600, height: 900 });
  await page.goto('/');
  await expect(page.locator('[data-summary-counter]').first()).toBeVisible({ timeout: 30_000 });
  const found = await baselines(page, '[data-summary-scope], [data-summary-counter] span:not(:has(*))');
  expect(found.length).toBeGreaterThan(4);
  const ys = found.map((one) => one.y);
  expect(Math.max(...ys) - Math.min(...ys), JSON.stringify(found)).toBeLessThanOrEqual(0.5);

  // The chip and the strip may stand in two lines of a row that wraps: then there is nothing to compare.
  const [chip] = await baselines(page, '[data-document-filters] .mantine-Chip-label > span:last-child');
  const strip = ys[0] ?? 0;
  if (chip !== undefined && Math.abs(chip.y - strip) < 15) expect(Math.abs(chip.y - strip), chip.text).toBeLessThanOrEqual(0.5);
});

test('filter row geometry: the other lists', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  for (const path of [
    '/projects', '/admin/audit', '/admin/campaign', '/admin/consistency', '/admin/jobs', '/admin/permits', '/admin/permits/types',
    '/admin/pi-data', '/admin/registries', '/admin/sources', '/admin/templates', '/admin/ui-strings', '/admin/units',
  ]) {
    await page.goto(path);
    await expect(page.getByRole('heading').first(), path).toBeVisible({ timeout: 30_000 });
    // Not every list has a row of fields; those that have one get a moment to draw it.
    await page.locator('[data-filter-row] .mantine-Input-input').first().waitFor({ timeout: 5_000 }).catch(() => undefined);
    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      await expect.poll(() => unevenFields(page), { message: `${path} ${String(width)}`, timeout: 5_000 }).toEqual([]);
    }
  }
});
