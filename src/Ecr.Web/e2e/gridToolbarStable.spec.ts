import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ integ-ux-inspector-textsize-required AC-5 (людина 29.11, панель таблиці 9.07: «Saved», «17 required cell(s) empty»,
 * «Recalculating…» між кнопками — «кнопки бігають по горизонталі то вліво, то вправо»): статуси живуть окремим рядком
 * стану під панеллю, тож зміна їхнього тексту не зсуває жодної кнопки. Вимір — x-координати кожної кнопки панелі
 * (`[data-grid-toolbar] button`) у 4 станах рядка стану × 3 ширини вікна: однакові.
 *
 * ⚠ Стани рядка стану відтворюються підстановкою тексту в сам рядок (`[data-grid-statusline]`) — найдовші реальні тексти
 * («Saving…», «Recalculating…», «17 required cells empty ‹ ›»): правка комірки на спільному стенді змінювала б дані інших
 * специфікацій, а перевіряється саме розкладка. Що статуси справді рендеряться в цьому рядку, тримає vitest
 * `DocumentGrid.toolbarZones.test.tsx`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

const States = ['', 'Saving…', 'Recalculating… · Saved', '17 required cells empty ‹ › · Recalculating… · Saved'];
// ✎ AC-5 п.4: 1100 — вузьке вікно, дії з рядками в «⋯» (NarrowToolbarQuery).
const Widths = [1920, 1440, 1280, 1100];

test.describe('gridToolbarStable: кнопки панелі таблиці не зсуваються від статусів', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('gridToolbarStable: x кнопок однакові в 4 станах × 3 ширини', async ({ page }) => {
    test.setTimeout(180_000);
    await page.setViewportSize({ width: 1440, height: 900 });
    await signIn(page);

    await page.goto(`/?periodKey=${PeriodKey}`);
    const link = page.locator('[data-documents-table] [data-document-row] a').first();
    await expect(link, 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
    await link.click();

    const toolbar = page.locator('[data-table-selected="true"] [data-grid-toolbar]').first();
    await expect(toolbar, 'панелі таблиці немає').toBeVisible({ timeout: 60_000 });
    await expect(page.locator('[data-table-selected="true"] [data-grid-statusline]').first()).toBeAttached();

    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      await setStatus(page, '');
      // ✎ b27 (прогін 46748219859: «0 кнопок» — вимір ішов раніше, ніж панель домалювала кнопки після зміни ширини):
      // спершу чекаємо кнопки (опитування), і лише тоді міряємо; сама перевірка нижче не послаблена.
      await expect
        .poll(async () => (await buttonXs(page)).length, {
          message: `${String(width)}: кнопки панелі не з'явились`,
          timeout: 30_000,
        })
        .toBeGreaterThan(1);
      const baseline = await buttonXs(page);
      expect(baseline.length, `${String(width)}: на панелі немає кнопок`).toBeGreaterThan(1);

      for (const state of States) {
        await setStatus(page, state);
        const xs = await buttonXs(page);
        expect(xs.length, `${String(width)} «${state}»: кнопки зникли чи з'явились`).toBe(baseline.length);
        xs.forEach((x, index) => {
          expect(Math.abs(x - (baseline[index] ?? Number.NaN)), `${String(width)} «${state}»: кнопка ${String(index)} зсунулась`).toBeLessThanOrEqual(0.5);
        });
      }
    }
    await setStatus(page, '');

    // ✎ AC-5 п.3: рідкісні дії й фільтри — у меню «View ▾» (закріплення колонок), не в панелі кнопок.
    await page.setViewportSize({ width: 1440, height: 900 });
    const selected = page.locator('[data-table-selected="true"]').first();
    await expect(selected.locator('[data-grid-toolbar] [data-grid-more-menu]')).toHaveCount(0);
    await selected.locator('[data-grid-view-menu]').click();
    const view = page.locator('[data-grid-view-dropdown]');
    await expect(view, 'меню View не відкрилось').toBeVisible({ timeout: 10_000 });
    await test.info().attach('toolbar-view-1440', { body: await page.screenshot(), contentType: 'image/png' });
    await selected.locator('[data-grid-view-menu]').click();

    // ✎ AC-5 п.4: вузьке вікно — «⋯» з діями рядків (якщо вони є в цієї таблиці), після «Add row».
    await page.setViewportSize({ width: 1100, height: 900 });
    const more = selected.locator('[data-grid-toolbar-zone="rows"] [data-grid-more-menu]');
    if ((await more.count()) > 0) {
      await more.click();
      await expect(page.locator('[data-grid-more-dropdown]')).toBeVisible({ timeout: 10_000 });
      await test.info().attach('toolbar-more-1100', { body: await page.screenshot(), contentType: 'image/png' });
      await more.click();
    }
  });
});

/** x лівого краю кожної кнопки панелі вибраної таблиці (порядок DOM). */
async function buttonXs(page: Page): Promise<number[]> {
  return page.evaluate(() =>
    Array.from(document.querySelectorAll<HTMLElement>('[data-table-selected="true"] [data-grid-toolbar] button')).map(
      (button) => button.getBoundingClientRect().left,
    ),
  );
}

/** Текст у рядку стану (підстановка — окремий вузол, який знімається; власні вузли React не чіпаються). */
async function setStatus(page: Page, text: string): Promise<void> {
  await page.evaluate((value) => {
    const line = document.querySelector('[data-table-selected="true"] [data-grid-statusline]');
    line?.querySelector('[data-e2e-status]')?.remove();
    if (line === null || value === '') return;
    const span = document.createElement('span');
    span.setAttribute('data-e2e-status', '');
    span.textContent = value;
    line.appendChild(span);
  }, text);
  // Перекомпонування — до наступного кадру.
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => resolve(null))));
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
