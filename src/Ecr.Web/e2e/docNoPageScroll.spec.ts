import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ fx-b82-ui-meds AC-0/AC-U (тестер b82, live doc 96, 1366×768): сторінка документа мала ~45 px власної прокрутки (813 px проти 768),
 * хоча макет A″ обіцяє «сітка вміщується під шапкою, прокручується лише сітка». Правило: для БУДЬ-ЯКОГО документа й вікна
 * заввишки ≥ 768 px `documentElement.scrollHeight == clientHeight` (прокрутка сторінки немає), а сітка не нижче 12rem.
 *
 * Запуск: workflow `e2e-stand` з `grep: docNoPageScroll`. Знімки — `ECR_E2E_REPORT_DIR` або `test-results`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? 'test-results';

const Cases = [
  { width: 1366, height: 768, xl: false },
  { width: 1600, height: 900, xl: false },
  { width: 1366, height: 768, xl: true },
] as const;

test.describe('docNoPageScroll: сторінка документа не прокручується, лише сітка', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const view of Cases) {
    const name = `${String(view.width)}×${String(view.height)}${view.xl ? ' XL' : ''}`;
    test(`docNoPageScroll: ${name} — два документи стенда без прокрутки сторінки`, async ({ page }) => {
      test.setTimeout(300_000);
      await page.setViewportSize({ width: view.width, height: view.height });
      await signIn(page);
      if (view.xl) await page.addInitScript(() => { document.documentElement.style.fontSize = '125%'; });

      await page.goto(`/?periodKey=${PeriodKey}`);
      const links = page.locator('[data-documents-table] [data-document-row] a');
      await expect(links.first(), 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
      const hrefs = [...new Set(await links.evaluateAll((items) => items.map((item) => item.getAttribute('href') ?? '').filter((h) => h !== '')))].slice(0, 2);
      expect(hrefs.length, 'потрібен хоч один документ').toBeGreaterThan(0);

      for (const [index, href] of hrefs.entries()) {
        await page.goto(href);
        await expect(page.locator('revo-grid .rgRow').first(), `сітки немає (${href})`).toBeVisible({ timeout: 60_000 });
        // Дати шапці й змінній висоти осісти (вимір за кадр, друга поправка за ще один).
        await page.waitForTimeout(2_000);
        const geometry = await page.evaluate(() => {
          const root = document.documentElement;
          const grid = document.querySelector('revo-grid')?.getBoundingClientRect();

          // Діагностика: найнижчі елементи сторінки (хто тримає висоту) і висота слота з його змінною.
          const clipped = (element: Element): boolean => {
            for (let up = element.parentElement; up !== null && up !== document.body; up = up.parentElement) {
              const style = getComputedStyle(up);
              if (style.overflowY !== 'visible' || style.position === 'fixed') return true;
            }

            return false;
          };
          const lowest = Array.from(document.body.querySelectorAll('*'))
            .filter((element) => !clipped(element))
            .map((element) => ({ element, bottom: element.getBoundingClientRect().bottom + window.scrollY }))
            .sort((a, b) => b.bottom - a.bottom)
            .slice(0, 3)
            .map(({ element, bottom }) => {
              const chain: string[] = [];
              for (let up: Element | null = element; up !== null && up !== document.body && chain.length < 5; up = up.parentElement) {
                chain.push(`${up.tagName.toLowerCase()}.${String(up.className).split(' ')[0] ?? ''}:${up.getBoundingClientRect().height.toFixed(0)}`);
              }

              return `bottom=${bottom.toFixed(0)} ${chain.join(' < ')}`;
            });
          const slot = document.querySelector('[data-table-slot]');
          const host = slot?.closest<HTMLElement>('.ecr-doc-split');

          return {
            scroll: root.scrollHeight, client: root.clientHeight, gridHeight: grid?.height ?? 0, gridBottom: grid?.bottom ?? 0,
            slotHeight: slot?.getBoundingClientRect().height ?? 0, slotTop: (slot?.getBoundingClientRect().top ?? 0) + window.scrollY,
            gridVar: host?.style.getPropertyValue('--ecr-grid-h') ?? '', lowest,
          };
        });
        expect(geometry.scroll - geometry.client, `${name}, ${href}: сторінка прокручується на ${String(geometry.scroll - geometry.client)} px (${JSON.stringify(geometry)})`).toBeLessThanOrEqual(0);
        expect(geometry.gridBottom, `${name}, ${href}: низ сітки за вікном`).toBeLessThanOrEqual(view.height);
        await shot(page, `doc-no-scroll-${String(view.width)}${view.xl ? '-xl' : ''}-${String(index)}`);
      }
    });
  }
});

test.describe('docNoPageScroll: сітка заповнює вікно донизу', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  const Sizes = [
    { width: 1366, height: 768 },
    { width: 1280, height: 800 },
    { width: 1600, height: 900 },
  ] as const;

  for (const size of Sizes) {
    test(`docNoPageScroll: ${String(size.width)}×${String(size.height)} — порожнє місце під вмістом ≤ 24 px (один аркуш, «Усі аркуші», повний екран)`, async ({ page }) => {
      test.setTimeout(300_000);
      await page.setViewportSize(size);
      await signIn(page);
      await page.goto(`/?periodKey=${PeriodKey}`);
      const links = page.locator('[data-documents-table] [data-document-row] a');
      await expect(links.first(), 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
      const hrefs = [...new Set(await links.evaluateAll((items) => items.map((item) => item.getAttribute('href') ?? '').filter((h) => h !== '')))].slice(0, 2);

      // Порожнє місце під вмістом: від найнижчого видимого елемента сторінки (поза прокручуваними контейнерами) до низу вікна.
      // ⚠ Не «рядок аркушів → низ вікна»: під рядком стоїть смужка «Calculation results» (28 px + проміжок 12) — це вміст, а не порожнеча.
      const measure = async (label: string): Promise<{ label: string; scroll: number; gap: number | null }> => {
        await page.waitForTimeout(2_000);
        return page.evaluate((text) => {
          const root = document.documentElement;
          const main = document.getElementById('main-content') ?? document.body;
          const clipped = (element: Element): boolean => {
            for (let up = element.parentElement; up !== null && up !== main; up = up.parentElement) {
              const style = getComputedStyle(up);
              if (style.overflowY !== 'visible' || style.position === 'fixed' || style.display === 'none') return true;
            }

            return false;
          };
          let bottom = 0;
          for (const element of Array.from(main.querySelectorAll('*'))) {
            const rect = element.getBoundingClientRect();
            if (rect.width === 0 || rect.height === 0 || clipped(element)) continue;
            if (getComputedStyle(element).position === 'fixed') continue;
            bottom = Math.max(bottom, rect.bottom);
          }
          const bar = document.querySelector('.ecr-sheet-panel .doc-sheet-bar');
          const barGap = bar === null ? 0 : window.innerHeight - bar.getBoundingClientRect().bottom;

          return { label: `${text} (рядок аркушів: ${barGap.toFixed(0)} px від низу)`, scroll: root.scrollHeight - root.clientHeight, gap: bar === null ? null : document.querySelector('.ecr-doc-work--full') === null ? window.innerHeight - bottom : barGap };
        }, label);
      };

      const rows: { label: string; scroll: number; gap: number | null }[] = [];
      for (const href of hrefs) {
        await page.goto(href);
        await expect(page.locator('revo-grid .rgRow').first(), `сітки немає (${href})`).toBeVisible({ timeout: 60_000 });
        rows.push(await measure(`${href} як відкрито`));

        // Один аркуш (перший у переліку «Усі аркуші»).
        const all = page.getByTestId('sheet-all');
        if (await all.count()) {
          await all.click();
          await page.getByRole('menuitem').first().click();
          await expect(page.locator('revo-grid .rgRow').first()).toBeVisible({ timeout: 60_000 });
          rows.push(await measure(`${href} один аркуш`));
        }

        // Повний екран: рядок біля низу вікна.
        const toggle = page.getByTestId('sheet-full-toggle');
        if (await toggle.count()) {
          await toggle.click();
          await expect(page.locator('.ecr-doc-work--full'), `${href}: повний екран не ввімкнувся`).toBeVisible({ timeout: 15_000 });
          rows.push(await measure(`${href} повний екран`));
          await toggle.click();
          await expect(page.locator('.ecr-doc-work--full')).toHaveCount(0, { timeout: 15_000 });
        }
      }

      const report = rows.map((row) => `${row.label}: scroll=${row.scroll.toFixed(0)} gap=${row.gap === null ? 'немає' : row.gap.toFixed(0)}`).join(' | ');
      for (const row of rows) {
        expect(row.scroll, `${String(size.width)}×${String(size.height)}: сторінка прокручується (${report})`).toBeLessThanOrEqual(0);
        if (row.gap !== null) {
          expect(row.gap, `${String(size.width)}×${String(size.height)}: порожнє місце під вмістом > 24 px (${report})`).toBeLessThanOrEqual(24);
          expect(row.gap, `${String(size.width)}×${String(size.height)}: вміст нижче вікна (${report})`).toBeGreaterThanOrEqual(-1);
        }
      }
    });
  }
});

async function shot(page: Page, name: string): Promise<void> {
  mkdirSync(ReportDir, { recursive: true });
  await page.screenshot({ path: path.join(ReportDir, `${name}.png`) });
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
