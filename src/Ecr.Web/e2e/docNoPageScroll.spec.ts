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
          const host = slot?.parentElement;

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
