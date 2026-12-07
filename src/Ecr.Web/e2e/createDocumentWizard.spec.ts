import { expect, test, type Page } from '@playwright/test';

/**
 * UI-31: «New document» — майстер (`KIT.md` §6.9, макет `screens-work.js` `openCreate`):
 * Project → Template → Sheets → Review (✎ Period clarity: без Period; ✎ B74 P4: крок Template). Прогін у браузері на стенді: справжній лінивий чанк,
 * справжні `document-template`/`periods`, повернення фокуса на кнопку-відкривач.
 *
 * ⚠ Документ НЕ створюється: прогін доходить до кроку Review і закривається — стенд
 * лишається тим самим для решти наборів.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

test.describe('Майстер створення документа', () => {
  test.skip(
    PeriodKey === '' || DocumentId === '',
    'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.',
  );

  test('модальний майстер «New document»: кроки до Review, Esc повертає фокус на кнопку', async ({ page }) => {
    await signIn(page, Operator.user, Operator.password);
    await page.goto('/');

    const opener = page.getByRole('button', { name: /New document|Новый документ|Жаңа құжат/i }).first();
    await expect(opener, 'немає кнопки створення документа').toBeVisible({ timeout: 30_000 });
    await opener.click();

    // ⚠ Іменований: після Esc поруч відкривається ще й «Discard what you entered?», і безіменний
    // `getByRole('dialog')` резолвився в обидва (strict mode, прогін 42456847877).
    const dialog = page.getByRole('dialog', { name: 'New document' });
    await expect(dialog).toBeVisible({ timeout: 10_000 });
    await expect(dialog.getByTestId('wizard-steps')).toBeVisible();

    const next = dialog.getByTestId('wizard-next');

    // Перший активний проєкт стенда.
    const projectField = dialog.getByRole('textbox').first();
    await projectField.click();
    // ⚠ Не `getByRole('option').first()`: на сторінці є нативний `<select>` фільтра
    // стану, і перший `option` — його «All states», а не проєкт.
    const projectOptions = page.getByRole('listbox', { name: /Project|Проект/i }).getByRole('option');
    await expect(projectOptions.first(), 'перелік проєктів не завантажився').toBeVisible({ timeout: 15_000 });
    // ✎ A-18 (dialogs-fields): єдиний активний проєкт обраний наперед і Next одразу доступний; з кількох —
    // Next вимкнений, доки людина не обрала. Обидві гілки перевіряються, жодна не пропускається.
    // ✎ A-18: лише ВИБІР людини робить майстер «з введеним» (hasInput); обраний наперед проєкт/шаблон — ні.
    let humanInput = false;
    if ((await projectField.inputValue()) === '') {
      humanInput = true;
      await expect(next, 'Next доступний до вибору проєкту').toBeDisabled();
    } else {
      await expect(next, 'єдиний проєкт обраний наперед, а Next вимкнений').toBeEnabled();
    }
    await page.getByRole('listbox', { name: /Project|Проект/i }).getByRole('option').filter({ hasNotText: /E2E[ -]?(groups|bottom)|E2E(Groups|Bottom|B74)Prj/i }).first().click();
    await expect(next, 'проєкт не обрався').toBeEnabled({ timeout: 15_000 });

    // ✎ B74 P4: крок Template — шаблони обраного проєкту; єдиний обраний сам, із кількох — перший.
    await next.click(); // → Template
    const templateField = dialog.getByRole('textbox', { name: /^Template/ });
    await expect(templateField, 'немає кроку Template').toBeVisible({ timeout: 15_000 });
    if ((await templateField.inputValue()) === '') {
      humanInput = true;
      await templateField.click();
      await page.getByRole('listbox', { name: /Template/ }).getByRole('option').first().click();
    }
    await expect(next, 'склад нового документа не приїхав').toBeEnabled({ timeout: 15_000 });

    await next.click(); // → Sheets (✎ Period clarity: кроку Period немає)
    const boxes = dialog.getByTestId('wizard-step-body').getByRole('checkbox');
    await expect(boxes.first(), 'у кроці Sheets немає жодного аркуша').toBeVisible();
    for (const box of await boxes.all()) await expect(box).toBeChecked();

    await next.click(); // → Review
    await expect(dialog.getByTestId('wizard-summary')).toBeVisible();
    await expect(dialog.getByTestId('wizard-apply')).toBeVisible();

    await page.keyboard.press('Escape');
    if (humanInput) {
      // Майстер із введеним просить підтвердити скасування («Discard what you entered?»).
      const discard = page.getByRole('dialog', { name: 'Discard what you entered?' });
      await expect(discard).toBeVisible({ timeout: 10_000 });
      await discard.getByRole('button', { name: 'Discard', exact: true }).click();
      await expect(dialog).toBeHidden({ timeout: 10_000 });
      await expect(discard).toBeHidden({ timeout: 10_000 });
    } else {
      // Усе обрано наперед (єдині проєкт і шаблон), людина нічого не вводила: губити нічого — закривається одразу.
      await expect(dialog).toBeHidden({ timeout: 10_000 });
      await expect(page.getByRole('dialog', { name: 'Discard what you entered?' })).toHaveCount(0);
    }
    await expect(opener, 'фокус не повернувся на кнопку-відкривач').toBeFocused();
  });
});

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({
    timeout: 30_000,
  });

  await page.getByLabel(/User name|Ім'я/i).fill(user);
  // ⚠ Роль, а не підпис: `getByLabel(/Password|Пароль/i)` резолвиться і в кнопку-тумблер
  // видимості пароля (`LoginPage.tsx`, Q-260).
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
