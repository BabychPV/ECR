import { randomBytes } from 'node:crypto';
import { expect, test, type APIResponse, type Browser, type Page } from '@playwright/test';
import { Operator, signIn } from './multiSheet';

/**
 * Кнопка «Справка» в шапці (`app/HelpButton.tsx`): відкриває довідку в новій вкладці
 * мовою інтерфейсу й на розділі поточного екрана; розділи `aNN` бачить лише адміністратор.
 *
 * ⚠ Люди — свіжі на кожен прогін (ролі стенда `E2EOperator` / `E2EAdmin`): спека міняє
 * мову профілю, і спільні `e2e-admin`/`e2e-operator` паралельних спек цього не мають бачити.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test -g "Help button"`.
 */
interface Person {
  readonly user: string;
  readonly password: string;
}

async function ok(response: APIResponse, what: string): Promise<void> {
  expect(response.status(), `${what}: ${String(response.status())} ${(await response.text()).slice(0, 800)}`).toBeLessThan(300);
}

function randomPassword(): string {
  return `${randomBytes(12).toString('base64url')}-aA7!`;
}

async function newPerson(browser: Browser, admin: Page, tag: string, role: string): Promise<Person> {
  const stamp = `${tag}-${String(Date.now())}`;
  const issued = randomPassword();
  const person = { user: `test-help-${stamp}`, password: randomPassword() };
  await ok(
    await admin.request.post('/api/v1/users', {
      data: { userName: person.user, provider: 'Local', sid: null, displayName: `Help ${stamp}`, initialPassword: issued, roleCodes: [role] },
    }),
    `користувач ${tag}`,
  );
  const context = await browser.newContext();
  const page = await context.newPage();
  await page.goto('/login');
  await ok(await page.request.post('/api/v1/login/local', { data: { userName: person.user, password: issued } }), `вхід ${tag}`);
  await ok(
    await page.request.post('/api/v1/auth/change-password', { data: { currentPassword: issued, newPassword: person.password } }),
    `разовий пароль ${tag}`,
  );
  await context.close();
  return person;
}

async function signedIn(
  browser: Browser,
  who: Person,
  language: 'ru' | 'en' | 'kz',
  viewport = { width: 1600, height: 1000 },
): Promise<Page> {
  const context = await browser.newContext({ viewport });
  const page = await context.newPage();
  await page.goto('/login');
  await ok(await page.request.post('/api/v1/login/local', { data: { userName: who.user, password: who.password } }), `вхід ${who.user}`);
  await ok(
    await page.request.put('/api/v1/me/preferences/language', {
      data: JSON.stringify(language),
      headers: { 'Content-Type': 'application/json' },
    }),
    `мова ${language}`,
  );
  return page;
}

const HelpName = /^(Справка|Help|Анықтама)$/u;

async function openHelp(page: Page, from: string): Promise<Page> {
  await page.goto(from);
  const button = page.getByRole('banner').getByRole('link', { name: HelpName });
  await expect(button).toBeVisible({ timeout: 30_000 });
  const [help] = await Promise.all([page.context().waitForEvent('page'), button.click()]);
  await help.waitForLoadState();
  return help;
}

test.describe('Help button', () => {
  let executor: Person;
  let admin: Person;

  test.beforeAll(async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    await signIn(page);
    expect(Operator.user).toBe('e2e-admin');
    executor = await newPerson(browser, page, 'exec', 'E2EOperator');
    admin = await newPerson(browser, page, 'adm', 'E2EAdmin');
    await context.close();
  });

  test('виконавець, ru: перелік документів → розділ 3, адмін-розділів немає', async ({ browser }) => {
    const page = await signedIn(browser, executor, 'ru');
    const button = page.getByRole('banner').getByRole('link', { name: 'Справка' });
    await page.goto('/');
    await expect(button).toHaveAttribute('title', 'Справка', { timeout: 30_000 });

    const help = await openHelp(page, '/');
    await expect(help).toHaveURL(/\/help\/ru\/03-dokumenty$/u);
    await expect(help.getByRole('heading', { name: '3. Список документов' })).toBeVisible({ timeout: 30_000 });
    const toc = help.getByRole('navigation', { name: 'Содержание' });
    await expect(toc.getByRole('link', { name: /^1\. / })).toBeVisible();
    await expect(toc.getByRole('link', { name: /^A\d/u })).toHaveCount(0);
    await expect(toc.getByRole('group', { name: 'Для администраторов' })).toHaveCount(0);
    // Мова — з профілю, ручного перемикача немає.
    await expect(help.getByRole('link', { name: 'English' })).toHaveCount(0);

    // Клік у змісті — клієнтський перехід: сторінка не перезавантажується і не «блимає» фейдом.
    await help.evaluate(() => {
      (window as unknown as { helpMarker: number }).helpMarker = 1;
    });
    await toc.getByRole('link', { name: /^4\. / }).click();
    await expect(help).toHaveURL(/\/help\/ru\/04-dokument$/u);
    await expect(help.getByRole('heading', { name: '4. Работа в документе' })).toBeVisible();
    expect(await help.evaluate(() => (window as unknown as { helpMarker?: number }).helpMarker)).toBe(1);
    await expect(help.locator('.ecr-route-transition--enter')).toHaveCount(0);

    // Прямий перехід на адмін-розділ — зміст, а не розділ.
    await help.goto('/help/ru/a05-bezopasnost');
    await expect(help).toHaveURL(/\/help\/ru\/index$/u);
    await expect(help.getByText('Только для администраторов')).toHaveCount(0);
    await page.context().close();
  });

  test('адміністратор, kz: безпека → розділ A5, адмін-розділи в змісті', async ({ browser }) => {
    const page = await signedIn(browser, admin, 'kz');
    const help = await openHelp(page, '/admin/security');
    await expect(help).toHaveURL(/\/help\/kz\/a05-bezopasnost$/u);
    await expect(help.locator('html')).toHaveAttribute('lang', /kk|kz/iu);
    await expect(help.getByRole('heading', { level: 2 }).filter({ hasText: /^A5\./u })).toBeVisible({ timeout: 30_000 });
    const toc = help.getByRole('navigation', { name: 'Мазмұны' });
    // A1–A8 і рецепти A9–A16 — окремою групою «Әкімшілерге» під роздільником; звичайні розділи — поза нею.
    const adminGroup = toc.getByRole('group', { name: 'Әкімшілерге' });
    await expect(adminGroup.getByRole('link', { name: /^A\d/u })).toHaveCount(16);
    await expect(adminGroup.getByRole('link', { name: /^1\. / })).toHaveCount(0);
    await expect(help.locator('article [data-help-group="admin"]')).toHaveText('Әкімшілерге');
    await page.context().close();
  });

  test('адміністратор, en: довідники → розділ A3 на підрозділі A3.1', async ({ browser }) => {
    const page = await signedIn(browser, admin, 'en');
    const help = await openHelp(page, '/admin/registries');
    await expect(help).toHaveURL(/\/help\/en\/a03-redaktirovanie-spravochnikov#sa3-1$/u);
    const section = help.locator('#sa3-1');
    await expect(section).toBeVisible({ timeout: 30_000 });
    await expect(section).toBeInViewport();
    // Знімок — файл зі збірки, а не порожнє місце.
    const src = await help.locator('.ecr-help-content img').first().getAttribute('src');
    expect(src, 'знімок розділу').toBeTruthy();
    const image = await help.request.get(src ?? '');
    expect(image.status()).toBe(200);
    expect(image.headers()['content-type']).toContain('image/webp');

    // Мова в профілі змінилась → довідка тією ж мовою на тій самій темі.
    await ok(
      await help.request.put('/api/v1/me/preferences/language', {
        data: JSON.stringify('ru'),
        headers: { 'Content-Type': 'application/json' },
      }),
      'мова ru',
    );
    // Мова в адресі, названа явно, діє (`/help/en/…` після перезавантаження лишається en);
    // кнопка в шапці будує адресу мовою профілю — ru, на тій самій темі.
    await help.reload();
    await expect(help).toHaveURL(/\/help\/en\/a03-redaktirovanie-spravochnikov#sa3-1$/u);
    const helpRu = await openHelp(page, '/admin/registries');
    await expect(helpRu).toHaveURL(/\/help\/ru\/a03-redaktirovanie-spravochnikov#sa3-1$/u);
    await expect(helpRu.locator('#sa3-1')).toBeVisible({ timeout: 30_000 });
    await page.context().close();
  });

  test('адміністратор, ru, телефон 375 px: зміст у шухляді, без горизонтальної прокрутки', async ({ browser }) => {
    const page = await signedIn(browser, admin, 'ru', { width: 375, height: 812 });
    await page.goto('/help/ru/04-dokument');
    await expect(page.getByRole('heading', { name: '4. Работа в документе' })).toBeVisible({ timeout: 30_000 });
    await expect(page.getByRole('navigation', { name: 'Содержание' })).toHaveCount(0);
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow, 'горизонтальна прокрутка сторінки').toBeLessThanOrEqual(0);

    await page.getByRole('button', { name: 'Содержание' }).click();
    const drawer = page.getByRole('dialog', { name: 'Содержание' });
    await expect(drawer.getByRole('group', { name: 'Для администраторов' })).toBeVisible();
    await drawer.getByRole('link', { name: /^8\. / }).click();
    await expect(page).toHaveURL(/\/help\/ru\/08-process-dokumenta$/u);
    await expect(drawer).toBeHidden();
    await page.context().close();
  });
});
