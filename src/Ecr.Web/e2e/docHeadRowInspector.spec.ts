import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ integ-ux-inspector-textsize-required AC-4 і AC-0 (людина 29.11, doc 96 Other Equipment):
 * - AC-4 (✎ doc-head-a2, макет A″): «Issues» — в ряду 2 шапки, «Discussion · History» — праворуч у ряду
 *   «▸ Document header · …» (✎ fx-doc-discussion-history-placement); цей ряд — під ним, від лівого краю; знімки 1440 і 1280;
 * - AC-0: інспектор розширюється перетягуванням лівого краю, ширина переживає перезавантаження.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

test.describe('docHeadRowInspector: шапка в рядку з Issues; ширина інспектора', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('docHeadRowInspector: AC-4 один рядок на 1440/1280; AC-0 перетягування і пам\'ять ширини', async ({ page }) => {
    test.setTimeout(180_000);
    await page.setViewportSize({ width: 1440, height: 900 });
    await signIn(page);
    await page.goto(`/?periodKey=${PeriodKey}`);
    const link = page.locator('[data-documents-table] [data-document-row] a').first();
    await expect(link, 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
    await link.click();

    // ✎ doc-head-a2: кнопки інспектора — в інструментах ряду 2 (`document-head-tools`); згорнута «Document header» — окремий ряд під ним.
    const triggers = page.locator('[data-testid="document-head-tools"] [data-inspector-triggers]');
    await expect(triggers, 'кнопок Issues у рядку шапки немає').toBeVisible({ timeout: 60_000 });
    const header = page.locator('[data-testid="document-header-panel"]');
    const headerToggle = page.locator('[data-testid="document-head-header-row"] [data-testid="document-header-toggle"]');
    const row2 = page.locator('[data-testid="document-toolbar"]');

    for (const width of [1440, 1280]) {
      await page.setViewportSize({ width, height: 900 });
      // Шапка розгорнута сама (поле вимагає уваги) — займає рядок цілком, порівнювати нічого.
      if ((await header.count()) > 0 && (await header.getAttribute('data-expanded')) === 'false') {
        const a = await headerToggle.boundingBox();
        const b = await triggers.boundingBox();
        const r = await row2.boundingBox();
        expect(a !== null && b !== null && r !== null, 'не виміряно').toBe(true);
        // ✎ doc-head-a2: кнопки Issues — у ряду 2; «Document header» — окремим рядом під ним, від лівого краю.
        expect((a?.y ?? 0) >= (r?.y ?? 0) + (r?.height ?? 0) - 1, `${String(width)}: «Document header» має бути під рядом 2`).toBe(true);
        expect((b?.y ?? 0) + (b?.height ?? 0) <= (r?.y ?? 0) + (r?.height ?? 0) + 1, `${String(width)}: кнопки Issues мають бути в ряду 2`).toBe(true);
        expect(Math.abs((a?.x ?? 0) - (r?.x ?? 0)), `${String(width)}: «Document header» не від лівого краю`).toBeLessThanOrEqual(4);
        // ✎ fx-doc-discussion-history-placement (людина 21.12, 22.12): Discussion · History — у тому ж ряду, біля правого краю.
        const c = await page.locator('[data-inspector-row="header"]').boundingBox();
        expect(c, `${String(width)}: Discussion · History не в ряду «Document header»`).not.toBeNull();
        expect(Math.abs((c?.y ?? 0) + (c?.height ?? 0) / 2 - (a?.y ?? 0) - (a?.height ?? 0) / 2), `${String(width)}: не один ряд`).toBeLessThanOrEqual(6);
        expect(Math.abs((c?.x ?? 0) + (c?.width ?? 0) - (r?.x ?? 0) - (r?.width ?? 0)), `${String(width)}: Discussion · History не від правого краю`).toBeLessThanOrEqual(3);
      }
      await test.info().attach(`docHeadRow-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
    }

    // AC-0: Issues → тягнемо лівий край на 200px ліворуч.
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.locator('[data-inspector-issues]').click();
    const aside = page.locator('aside.ecr-insp');
    await expect(aside).toBeVisible({ timeout: 15_000 });
    const before = (await aside.boundingBox())?.width ?? 0;
    const handle = aside.locator('[data-inspector-resize]');
    const box = await handle.boundingBox();
    expect(box, 'ручки ширини немає').not.toBeNull();
    const x = (box?.x ?? 0) + (box?.width ?? 0) / 2;
    const y = (box?.y ?? 0) + 200;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x - 200, y, { steps: 8 });
    await page.mouse.up();
    const after = (await aside.boundingBox())?.width ?? 0;
    expect(after - before, 'інспектор не розширився').toBeGreaterThanOrEqual(150);

    await page.reload();
    await expect(page.locator('aside.ecr-insp')).toBeVisible({ timeout: 60_000 });
    const reloaded = (await page.locator('aside.ecr-insp').boundingBox())?.width ?? 0;
    expect(Math.abs(reloaded - after), 'ширина не запам\'яталась').toBeLessThanOrEqual(2);
    await test.info().attach('inspector-wide-1440', { body: await page.screenshot(), contentType: 'image/png' });

    // Повернути типову ширину: оператор спільний для інших специфікацій.
    await page.evaluate(() => window.localStorage.removeItem('ecr.inspector.width'));
  });
});

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
