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

/** A fresh stand has none of these, and a list without rows hides its row of fields: then the browser gets one row. */
const OneRow: Readonly<Record<string, object>> = {
  '/api/v1/permits': {
    id: 1, number: 'E2E-1', typeCode: 'E2E', typeNameL10n: { en: 'E2E' }, status: 'Draft', location: null, issueDate: null, validFrom: null,
    validTo: null, actualEnd: null, endsInDays: null, tableCount: 0, rowCount: 0, boundSheetCount: 0, usedInDocumentCount: 0, updatedAt: null,
    updatedByDisplayName: null,
  },
  '/api/v1/sources': {
    id: 1, code: 'E2E_ENTITY', displayName: 'E2E', entityPath: null, dataSourceId: 1, dataSourceCode: 'E2E', transport: 'PiWebApi', isActive: true,
    lastRun: null, oldestGap: null, onMissingInSource: 'Ignore', validFromAttribute: null, validToAttribute: null, validToInclusive: false,
  },
  '/api/v1/methodologies': { id: 1, code: 'E2E_METHOD', group: null, nameL10n: { values: { en: 'E2E' } }, versions: [] },
  '/api/v1/report-datasets': {
    id: 1, code: 'E2E_SET', name: { en: 'E2E' }, consumer: null, hasDraft: true, isActive: true, publishedAt: null, publishedRevision: null, templates: [],
  },
};

test('filter row geometry: the other lists', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  for (const [path, row] of Object.entries(OneRow)) {
    await page.route((url) => url.pathname === path, async (route) => {
      const response = await route.fetch();
      const answer = (await response.json()) as unknown[] | { items: unknown[] };
      const filled = Array.isArray(answer)
        ? (answer.length === 0 ? [row] : answer)
        : (answer.items.length === 0 ? { ...answer, items: [row] } : answer);
      await route.fulfill({ response, json: filled });
    });
  }
  for (const path of [
    '/admin/audit', '/admin/consistency', '/admin/jobs', '/admin/permits', '/admin/pi-data', '/admin/registries',
    // Every tab has fields of its own: what is read, the history, what was not applied.
    '/admin/sources', '/admin/sources?tab=runs', '/admin/sources?tab=notApplied',
    '/admin/templates', '/admin/ui-strings', '/admin/units', '/admin/methodologies', '/admin/gas-composition',
    '/admin/external-calculations', '/admin/report-datasets', '/admin/security?tab=grants',
  ]) {
    await page.goto(path);
    await expect(page.getByRole('heading').first(), path).toBeVisible({ timeout: 30_000 });
    // Without a row of fields there is nothing to measure, and the check would pass by saying nothing.
    const field = page.locator('[data-filter-row] .mantine-Input-input').first();
    await expect.soft(field, `${path}: no row of fields`).toBeVisible({ timeout: 15_000 });
    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      await expect.poll(() => unevenFields(page), { message: `${path} ${String(width)}`, timeout: 5_000 }).toEqual([]);
    }
  }
});

test('filter row geometry: a toast on the header ends before the search, also beside a long user name', async ({ page }) => {
  const name = 'EXAMPLE-DOMAIN\\Aleksandra-Konstantinovna.Example-Environmental-Reporting';
  await signIn(page);
  await page.route('**/api/v1/me', async (route) => {
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...((await response.json()) as object), userName: name } });
  });
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    await page.goto('/');
    const shown = page.locator('.ecr-app-header').getByTitle(name, { exact: true });
    await expect(shown, 'the whole name is in the title').toBeVisible({ timeout: 30_000 });
    expect(await shown.evaluate((element) => element.scrollWidth > element.clientWidth), 'the name is shortened').toBe(true);

    // The place of the toasts has its size also while it is empty.
    const toasts = page.locator(".mantine-Notifications-root[data-position='top-center']");
    await expect(toasts).toBeAttached();
    // The search is a part that is loaded after the header: without it there is nothing to measure against.
    await expect(page.locator(".ecr-app-header [aria-keyshortcuts^='Control+K']")).toBeVisible({ timeout: 30_000 });
    // Both in one reading: the number of tasks comes later, moves the search and the place of the toasts with it.
    const place = await toasts.evaluate((element) => {
      const box = element.getBoundingClientRect();
      const search = document.querySelector(".ecr-app-header [aria-keyshortcuts^='Control+K']")?.getBoundingClientRect().left;
      return { left: box.left, right: box.right, top: box.top, search: search ?? -1 };
    });
    expect(place.top).toBe(0);
    expect(place.right - place.left).toBeGreaterThan(300);
    expect(place.right, `${String(width)}: the toast lies on the search`).toBeLessThanOrEqual(place.search);
  }
});
