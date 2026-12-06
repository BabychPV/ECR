import { expect, test, type Page } from '@playwright/test';

/**
 * b47 (скарга людини 05.12): на довгій сторінці клік «Search or run a command (Ctrl K)» чи «My tasks» у шапці смикає
 * вертикальну смугу прокрутки й усе вікно.
 *
 * Причина (виміряно покадрово, `requestAnimationFrame`, стенд): модалка/шухляда Mantine блокують прокрутку `body`
 * (`react-remove-scroll`): смуга зникає (viewport +15 px), `body` компенсує це `margin-right: 15px` — вміст стоїть, а от
 * `AppShell.Header` (fixed) отримує `right: 15px !important` (клас `zeroRight`) і має в Mantine
 * `transition-property: transform, left, right`. Тож при відкритті шапка спершу розтягується до 1440 px і за ~150 мс
 * «з'їжджає» назад до 1425 px (права кнопка 1413 → 1428 → 1413), а при закритті навпаки — провалюється до 1410 і
 * повертається: кнопки шапки їздять на 15 px. Фікс — `right` вилучено з переходу шапки (`appHeaderScrollLock.css`).
 *
 * Мірило — покадрові вимірювання від кліку до кінця закриття: розкид (max − min) ширини й правої межі шапки, правої
 * кнопки, `x`/ширини вмісту ≤ 1 px і `scrollY` без змін. Обидві теми; шухляда, палітра й меню користувача.
 *
 * ⚠ Playwright запускає headless Chromium з `--hide-scrollbars`: смуги немає, і дефекту не видно. Тому прапорець
 * знято (`ignoreDefaultArgs`), а тест сам вимагає, щоб смуга була (`scrollbarWidth > 0`) — інакше він доводив би нічого.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1 -Grep "Header.overlays"`).
 */
test.use({ launchOptions: { ignoreDefaultArgs: ['--hide-scrollbars'] } });

const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

/** Найдовша сторінка, що є на кожному стенді: перелік рядків інтерфейсу (понад тисячу рядків). */
const LongPage = '/admin/ui-strings';

const Tolerance = 1;

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ensureScheme(page: Page, scheme: 'light' | 'dark'): Promise<void> {
  const html = page.locator('html');
  if ((await html.getAttribute('data-mantine-color-scheme')) !== scheme) {
    await page.locator('.ecr-app-header button[aria-haspopup="menu"]').first().click();
    await page.getByText(scheme === 'dark' ? 'Dark' : 'Light', { exact: true }).first().click();
    await page.keyboard.press('Escape');
  }
  await expect(html, `тема ${scheme} не застосувалась`).toHaveAttribute('data-mantine-color-scheme', scheme, { timeout: 15_000 });
}

/** Покадровий запис геометрії, що не має рухатись. Ключі — у `Fields`. */
const Fields = ['scrollY', 'headerRight', 'headerWidth', 'userButtonRight', 'contentX', 'contentWidth'] as const;
type Field = (typeof Fields)[number];
type Spread = Record<Field, number> & { scrollbarWidthBefore: number };

async function startSampling(page: Page): Promise<void> {
  await page.evaluate(() => {
    const w = window as unknown as { __samples: number[][]; __sampling: boolean; __sb: number };
    w.__samples = [];
    w.__sampling = true;
    w.__sb = window.innerWidth - document.documentElement.clientWidth;
    const header = document.querySelector('.ecr-app-header') as HTMLElement;
    const buttons = Array.from(header.querySelectorAll('button[aria-haspopup]'));
    const user = buttons[buttons.length - 1] as HTMLElement;
    const content = document.querySelector('main#main-content > *') as HTMLElement;
    const tick = (): void => {
      const h = header.getBoundingClientRect();
      const c = content.getBoundingClientRect();
      w.__samples.push([window.scrollY, h.right, h.width, user.getBoundingClientRect().right, c.x, c.width]);
      if (w.__sampling) requestAnimationFrame(tick);
    };
    tick();
  });
}

async function stopSampling(page: Page): Promise<Spread> {
  return page.evaluate(() => {
    const w = window as unknown as { __samples: number[][]; __sampling: boolean; __sb: number };
    w.__sampling = false;
    const names = ['scrollY', 'headerRight', 'headerWidth', 'userButtonRight', 'contentX', 'contentWidth'];
    const result: Record<string, number> = { scrollbarWidthBefore: w.__sb };
    names.forEach((name, column) => {
      const values = w.__samples.map((row) => row[column] ?? 0);
      result[name] = Math.max(...values) - Math.min(...values);
    });
    return result as Spread;
  });
}

function expectStill(what: string, spread: Spread): void {
  expect(spread.scrollbarWidthBefore, 'на стенді немає смуги прокрутки — тест нічого б не довів').toBeGreaterThan(0);
  expect(Math.round(spread.scrollY), `${what}: scrollY змінився`).toBe(0);
  for (const field of Fields.filter((name) => name !== 'scrollY')) {
    expect(spread[field], `${what}: ${field} їздить на ${String(spread[field])} px (допуск ${String(Tolerance)})`).toBeLessThanOrEqual(Tolerance);
  }
}

async function openLongPage(page: Page, scheme: 'light' | 'dark'): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 800 });
  await signIn(page);
  await ensureScheme(page, scheme);
  await page.goto(LongPage);
  await expect(page.locator('main#main-content')).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => page.evaluate(() => document.documentElement.scrollHeight), { timeout: 30_000 }).toBeGreaterThan(2_000);
  await page.evaluate(() => window.scrollTo(0, 600));
  await expect.poll(() => page.evaluate(() => Math.round(window.scrollY))).toBe(600);
  // Лінива сторінка доповнюється — даємо їй осісти, щоб прив'язка прокрутки не рухала `scrollY` сама.
  await page.waitForTimeout(1_500);
}

test.describe('Header overlays do not shift the page (scroll lock)', () => {
  for (const scheme of ['light', 'dark'] as const) {
    for (const [name, index] of [
      ['Search or run a command', 0],
      ['My tasks', 1],
    ] as const) {
      test(`${name}: відкрити й закрити — шапка, вміст і scrollY не їздять (${scheme})`, async ({ page }) => {
        await openLongPage(page, scheme);
        await startSampling(page);

        await page.locator('.ecr-app-header button[aria-haspopup="dialog"]').nth(index).click();
        await expect(page.getByRole('dialog')).toBeVisible();
        await expect(page.locator('body')).toHaveAttribute('data-scroll-locked', /\d/);
        await page.waitForTimeout(700);
        await page.keyboard.press('Escape');
        await expect(page.getByRole('dialog')).toBeHidden();
        await expect(page.locator('body')).not.toHaveAttribute('data-scroll-locked', /\d/);
        await page.waitForTimeout(700);

        expectStill(`${name} (${scheme})`, await stopSampling(page));
      });
    }

    test(`Меню користувача (мова, тема): відкрити й закрити не рухає шапку, вміст і scrollY (${scheme})`, async ({ page }) => {
      await openLongPage(page, scheme);
      await startSampling(page);

      await page.locator('.ecr-app-header button[aria-haspopup="menu"]').first().click();
      await expect(page.getByRole('menu')).toBeVisible();
      await page.waitForTimeout(700);
      await page.keyboard.press('Escape');
      await expect(page.getByRole('menu')).toBeHidden();
      await page.waitForTimeout(700);

      expectStill(`меню користувача (${scheme})`, await stopSampling(page));
    });
  }

  test.afterEach(async ({ page }) => {
    // Тему зберігає сервер: повертаємо світлу, щоб наступні набори бачили звичну.
    if (page.url().includes('/login') || !page.url().startsWith('http')) return;
    await page.keyboard.press('Escape');
    await ensureScheme(page, 'light');
  });
});
