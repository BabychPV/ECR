import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';

/**
 * integ-rds-ux (AC-0…AC-5) проти РЕАЛЬНОГО стенда (`-Grep reportDatasetsHumanFlow`): кроки людини в редакторі набору —
 * підпис джерела → комірка → «Taken from» → Check → Publish. Результат Check видно біля кнопки без прокрутки; після правки
 * він «застарів»; діалог публікації сам перевіряє чернетку і вимикає «Publish» з поясненням; діалог нового джерела каже,
 * чого бракує; «Clear cell» не накривається списком.
 *
 * ⛔ Без стенда файл ПАДАЄ (`beforeAll`), а не пропускається (honesty-guard, `globalSetup.ts`).
 * ⚠ Набір лишається у базі стенда чернеткою; код унікальний на прогін. Джерело — таблиця, якої на стенді може не бути:
 * сервер приймає опис із таким джерелом у чернетці (перевірка називає, що вʼюхи немає), а кроки комірки йдуть лише тоді.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ShotsDir = process.env['ECR_E2E_SHOTS'] ?? '';
const Suffix = String(Date.now() % 10_000_000);
const Code = `E2eFlow${Suffix}`;

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 768 } });
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())}`).toBe(true);

  return context;
}

async function shot(page: Page, name: string): Promise<void> {
  if (ShotsDir === '') {
    return;
  }

  mkdirSync(ShotsDir, { recursive: true });
  for (const [width, height] of [
    [1366, 768],
    [1600, 900],
  ] as const) {
    await page.setViewportSize({ width, height });
    await page.screenshot({ path: join(ShotsDir, `${name}-${String(width)}.png`) });
  }

  await page.setViewportSize({ width: 1366, height: 768 });
}

test.describe('reportDatasets: кроки людини в редакторі набору', () => {
  test.beforeAll(() => {
    if (PeriodKey === '') {
      throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD (tools/e2e-stand.ps1)');
    }
  });

  test.describe.configure({ timeout: 300_000 });

  test('Label → комірка → Taken from → Check поруч із кнопкою → правка робить його застарілим → Publish заблоковано з поясненням', async ({ browser }) => {
    const admin = await signedIn(browser);
    const page = await admin.newPage();

    try {
      const source = {
        templateCode: 'E2eNoSuchTemplate',
        sheetCode: 'S',
        tableCode: 'T',
        shape: 'Wide',
        label: null,
        fromYearMonth: null,
        toYearMonth: null,
        succeeds: null,
        templateVersions: null,
        rowFilter: null,
        joins: null,
        map: {},
      };
      const spec = (sources: object[]): object => ({
        schema: 1,
        code: Code,
        name: { en: `E2E flow ${Suffix}`, ru: `E2E flow ${Suffix}`, kz: `E2E flow ${Suffix}` },
        description: null,
        consumer: null,
        columns: [
          { code: 'Volume', kind: 'Number' },
          { code: 'Note', kind: 'Text' },
        ],
        sources,
      });
      let created = await admin.request.post('/api/v1/report-datasets', { data: spec([source]) });
      const withSource = created.ok();
      if (!withSource) {
        created = await admin.request.post('/api/v1/report-datasets', { data: spec([]) });
      }

      expect(created.ok(), `створення набору: ${String(created.status())} ${await created.text()}`).toBe(true);
      const { datasetId } = (await created.json()) as { datasetId: number };

      await page.goto(`/admin/report-datasets/${String(datasetId)}`);
      await expect(page.getByRole('button', { name: 'Check', exact: true })).toBeVisible({ timeout: 120_000 });

      // ── Check: результат поруч із кнопкою, без прокрутки ──────────────────────────
      await page.getByRole('button', { name: 'Check', exact: true }).click();
      const result = page.locator('[data-dataset-check]');
      await expect(result).toBeVisible({ timeout: 60_000 });
      await expect(result, 'результат перевірки видно без прокрутки').toBeInViewport({ ratio: 0.6 });
      const box = await result.boundingBox();
      expect(box === null ? 9999 : box.y, 'результат стоїть угорі, під заголовком сторінки').toBeLessThan(420);
      await shot(page, 'check-result');

      // ── Правка після перевірки: результат «застарів», а не «можна публікувати» ─────────
      await page.getByRole('textbox', { name: 'New column code' }).fill('Extra');
      await page.getByRole('button', { name: 'Add column' }).click();
      await expect(result.locator('[data-check-stale]')).toBeVisible();
      await expect(result.getByText('Can be published')).toHaveCount(0);

      // ── Нове джерело: що ще потрібно ───────────────────────────────────────────────
      await page.getByRole('button', { name: 'Add source' }).click();
      const dialog = page.getByRole('dialog', { name: 'New source' });
      await expect(dialog).toBeVisible();
      const needed = dialog.locator('[data-still-needed]');
      await expect(needed).toContainText('Template');
      await expect(needed).toContainText('Sheet');
      await expect(needed).toContainText('Table');
      await expect(needed).not.toContainText('Template table');
      await shot(page, 'new-source');
      if (withSource) {
        const continues = dialog.getByRole('textbox', { name: /Continues source/ });
        const first = dialog.getByRole('textbox', { name: /First month/ });
        const a = await continues.boundingBox();
        const b = await first.boundingBox();
        expect(a !== null && b !== null && Math.abs(a.y - b.y) < 2, 'поля «Continues source» і «First month» на одній лінії').toBe(true);
      }

      await page.keyboard.press('Escape');
      await expect(dialog).toBeHidden();

      if (withSource) {
        // ── Label джерела: чернетка стає зміненою, підпис видно в матриці ───────────────
        await page.getByRole('textbox', { name: /^Label of source/ }).first().fill('sdfgdh');
        await expect(page.getByText('Unsaved changes', { exact: true }).first()).toBeVisible();
        await expect(page.locator('[data-dataset-matrix] thead')).toContainText('sdfgdh');

        // ── Комірка → Taken from: підказка видна повністю, «Clear cell» не накрито ───────
        await page.locator('[data-matrix-cell="Volume:1"]').click();
        const panel = page.locator('[data-dataset-cell]');
        await panel.getByRole('textbox', { name: 'Value comes from' }).click();
        await page.getByRole('option', { name: 'Source column' }).click();
        await expect(panel.getByText('The source table itself, or a view joined to it.')).toBeVisible();
        const hint = await panel.getByText('The source table itself, or a view joined to it.').evaluate((node) => node.scrollWidth <= node.clientWidth + 1);
        expect(hint, 'підказка «Taken from» не обрізана').toBe(true);
        const clear = panel.getByRole('button', { name: 'Clear cell' });
        await expect(clear).toBeVisible();
        const clearBox = await clear.boundingBox();
        await panel.getByRole('textbox', { name: /Taken from/ }).click();
        const dropdown = page.getByRole('listbox').first();
        const dropBox = await dropdown.boundingBox();
        expect(
          clearBox !== null && dropBox !== null && (dropBox.y >= clearBox.y + clearBox.height || dropBox.y + dropBox.height <= clearBox.y),
          'список «Taken from» не накриває «Clear cell»',
        ).toBe(true);
        await shot(page, 'cell-panel');
        await page.keyboard.press('Escape');
      }

      // ── Збереження і Publish: діалог сам перевіряє чернетку ───────────────────────
      await page.getByRole('button', { name: 'Save draft' }).click();
      await expect(page.getByText('Unsaved changes', { exact: true })).toHaveCount(0, { timeout: 60_000 });
      await page.getByRole('button', { name: 'Check', exact: true }).click();
      await expect(result.locator('[data-check-stale]')).toHaveCount(0, { timeout: 60_000 });
      const verdictCannot = await result.getByText('Cannot be published').count();

      await page.getByRole('button', { name: 'Publish', exact: true }).click();
      const publish = page.getByRole('dialog', { name: 'Publish the draft' });
      await expect(publish).toBeVisible();
      await publish.getByRole('textbox', { name: 'Reason' }).fill('e2e human flow');
      if (verdictCannot > 0) {
        await expect(publish.locator('[data-publish-check]')).toBeVisible({ timeout: 60_000 });
        await expect(publish.getByText(/Cannot be published: fix the errors below/).first()).toBeVisible();
        await expect(publish.getByRole('button', { name: 'Publish', exact: true }), 'Publish вимкнено, коли перевірка не пройшла').toBeDisabled();
        await shot(page, 'publish-blocked');
      } else {
        await expect(publish.locator('[data-publish-checking]')).toHaveCount(0, { timeout: 60_000 });
        await expect(publish.getByRole('button', { name: 'Publish', exact: true })).toBeEnabled();
      }
    } finally {
      await admin.close();
    }
  });
});
