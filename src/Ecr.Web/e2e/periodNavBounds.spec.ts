import { expect, test, type Page } from '@playwright/test';
import { firstDataCell } from './gridCells';

/**
 * PERIODNAV (P1): стрілка періоду не виходить за період проєкту; адреса з періодом поза проєктом не
 * лишає глухого кута; перемикання періоду не крутить сторінку.
 *
 * ⚠ Межі проєкту беруться з API стенда (`GET /projects/{id}/periods`), а не зашиті: набір не залежить від дати.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

test.describe('Період документа: межі проєкту (PERIODNAV)', () => {
  test.skip(
    PeriodKey === '' || DocumentId === '',
    'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.',
  );

  async function projectPeriods(page: Page): Promise<number[]> {
    const summary = await page.request.get(`/api/v1/documents/${DocumentId}`);
    expect(summary.ok(), 'картка документа без періоду').toBe(true);
    const { projectId } = (await summary.json()) as { projectId: number };
    const calendar = await page.request.get(`/api/v1/projects/${String(projectId)}/periods`);
    expect(calendar.ok(), 'календар проєкту').toBe(true);
    const body = (await calendar.json()) as { periods: { periodKey: number }[] };

    return body.periods.map((period) => period.periodKey).sort((a, b) => a - b);
  }

  test('на останньому періоді › вимкнена; адреса за межею веде на останній допустимий', async ({ page }) => {
    test.slow();
    await signIn(page, Operator.user, Operator.password);
    const periods = await projectPeriods(page);
    const last = periods[periods.length - 1] as number;

    await page.goto(`/documents/${DocumentId}?periodKey=${String(last)}`);
    const next = page.getByRole('button', { name: 'Next period' });
    await expect(next, 'стрілка › на останньому періоді проєкту').toBeDisabled({ timeout: 30_000 });

    // Рік уперед від останнього періоду - гарантовано поза проєктом.
    await page.goto(`/documents/${DocumentId}?periodKey=${String(last + 100)}`);
    await page.waitForURL((url) => url.searchParams.get('periodKey') === String(last), { timeout: 30_000 });
    await expect(page.getByRole('button', { name: 'Next period' }), 'після переходу екран робочий').toBeDisabled({
      timeout: 30_000,
    });
    await expect(page.getByRole('button', { name: 'Previous period' })).toBeVisible();
  });

  test('перемикання періоду не зсуває прокрутку сторінки', async ({ page }) => {
    test.slow();
    await signIn(page, Operator.user, Operator.password);
    const periods = await projectPeriods(page);
    test.skip(periods.length < 2, 'у проєкті один період - перемикати нікуди');
    const last = periods[periods.length - 1] as number;
    const before = periods[periods.length - 2] as number;

    await page.goto(`/documents/${DocumentId}?periodKey=${String(before)}`);
    const next = page.getByRole('button', { name: 'Next period' });
    await expect(next).toBeEnabled({ timeout: 30_000 });
    await expect(page.locator('[data-doc-sheet-strip]').first()).toBeVisible({ timeout: 30_000 });

    // ⛔ The page is measured when its table stands, not its skeleton: the skeleton was taller than the page, 182 px of room at 1.1 s were none at
    // 1.6 s, and the scroll position fell to 0 (51430932400). A finished page fits an ordinary window, so the window is low: before, the test
    // either met the skeleton or skipped itself.
    await page.setViewportSize({ width: 1366, height: 420 });
    await expect(firstDataCell(page.locator('revo-grid').first()), 'сітка періоду не намалювалась').toBeVisible({ timeout: 60_000 });
    const roomNow = (): Promise<number> => page.evaluate(() => document.documentElement.scrollHeight - window.innerHeight);
    let room = -1;
    await expect
      .poll(async () => { const last = room; room = await roomNow(); return room === last ? room : -1; }, { message: 'the page does not come to rest with room to scroll', intervals: [500], timeout: 30_000 })
      .toBeGreaterThanOrEqual(150);
    const target = Math.min(400, room);
    await page.evaluate((y) => window.scrollTo(0, y), target);
    const startY = await page.evaluate(() => window.scrollY);
    expect(startY).toBeGreaterThan(0);

    // Перемикач періоду має лишатися досяжним: клік по ньому з прокрученої сторінки (Playwright докручує сам),
    // але міряємо позицію ПІСЛЯ того, як клік спрацював і сторінка перемалювалась.
    await page.evaluate(() => window.scrollTo(0, 0));
    await next.click();
    await page.waitForURL((url) => url.searchParams.get('periodKey') === String(last), { timeout: 30_000 });
    await expect(page.locator('[data-doc-sheet-strip]').first()).toBeVisible({ timeout: 30_000 });
    // Розкладка стабілізується (скелет -> документ).
    await page.waitForTimeout(1_500);
    const flat = await page.evaluate(() => window.scrollY);
    expect(flat, 'з верху сторінки перемикання не має зсувати вниз').toBeLessThanOrEqual(5);

    // Те саме з прокруткою: позиція зберігається (допуск - перемальований вміст).
    await page.evaluate((y) => window.scrollTo(0, y), Math.min(startY, 120));
    const y0 = await page.evaluate(() => window.scrollY);
    // DOM-клік: locator.click() сам докручує кнопку в поле зору і міняв би scrollY ДО перемикання.
    await page.getByRole('button', { name: 'Previous period' }).evaluate((button) => (button as HTMLButtonElement).click());
    await page.waitForURL((url) => url.searchParams.get('periodKey') === String(before), { timeout: 30_000 });
    await expect(page.locator('[data-doc-sheet-strip]').first()).toBeVisible({ timeout: 30_000 });
    // ✎ Борги 27.11 (п. 8, флейк «scrollY 120 -> 0»): зрізи сітки вантажаться ПІСЛЯ картки й переліку таблиць, і скелет сітки,
    // нижчий за вікно, притискав прокрутку до 0 уже після утримання (40 кадрів). Утримання тепер — за часом
    // (`holdScrollPosition`, 5 с); тут — дочекатися сітки (скелет -> сітка), а тоді позиції, а не фіксовані 1,5 с.
    await expect(page.locator('revo-grid').first(), 'сітка періоду не намалювалась').toBeVisible({ timeout: 30_000 });
    // ✎ 27.11 (b21): у іншому періоді сторінка може бути НИЖЧОЮ (менше рядків) — тоді браузер законно притискає прокрутку
    // до максимуму, якого вже менше за y0 (аж до 0, якщо сторінка влазить у вікно). Очікування — min(y0, доступна прокрутка).
    await expect
      .poll(
        async () =>
          page.evaluate((start) => {
            const room = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
            return Math.abs(window.scrollY - Math.min(start, room));
          }, y0),
        { message: `scrollY після перемикання далі ніж на 60 px від min(${String(y0)}, доступна прокрутка)`, timeout: 10_000 },
      )
      .toBeLessThanOrEqual(60);
  });
});

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({
    timeout: 30_000,
  });

  await page.getByLabel(/User name|Ім'я/i).fill(user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
