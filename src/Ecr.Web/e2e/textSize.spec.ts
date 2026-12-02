import { expect, test } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * AC-1 «розмір тексту A / A+ / A++»: меню користувача → A++ → перезавантаження → розмір збережено
 * (сервер, не лише localStorage), текст і висота рядків таблиць більші.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

test.describe('Розмір тексту (AC-1)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('екран входу без перемикача розміру тексту (він лише в застосунку)', async ({ page }) => {
    await page.goto('/');
    await expect(page.getByRole('textbox', { name: /Password|Пароль/i })).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId('text-size-switcher')).toHaveCount(0);
  });

  test('A++ зберігається після перезавантаження, шрифт і висота кнопок більші', async ({ page }) => {
    test.setTimeout(120_000);
    await signIn(page);

    const fontOf = (): Promise<number> =>
      page.evaluate(() => parseFloat(getComputedStyle(document.querySelector('main') ?? document.body).fontSize));

    const openMenu = async (): Promise<void> => {
      await page.getByRole('button', { name: /admin|@|user/i }).first().click();
    };

    await openMenu();
    const before = await page.getByTestId('text-size-xlarge').boundingBox();
    const fontBefore = await fontOf();
    await page.getByTestId('text-size-xlarge').click();
    await expect(page.locator('html')).toHaveAttribute('data-ecr-text-size', 'xlarge');
    expect(await fontOf()).toBeGreaterThan(fontBefore);

    const after = await page.getByTestId('text-size-xlarge').boundingBox();
    expect(after?.height ?? 0).toBeGreaterThan(before?.height ?? 0);

    // Сервер теж тримає значення (інший браузер/ПК отримає те саме).
    await expect
      .poll(async () => {
        const all = (await (await page.request.get('/api/v1/me/preferences')).json()) as { key: string; value: unknown }[];
        return all.find((p) => p.key === 'textSize')?.value;
      })
      .toBe('xlarge');

    await page.evaluate(() => {
      localStorage.removeItem('ecr.textSize');
    });
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-ecr-text-size', 'xlarge', { timeout: 30_000 });

    // Повертаємо стандартний, щоб не лишити стенд зі збільшеним текстом.
    await openMenu();
    await page.getByTestId('text-size-normal').click();
    await expect(page.locator('html')).toHaveAttribute('data-ecr-text-size', 'normal');
  });
});
