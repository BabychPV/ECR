import { expect, type Locator, type Page } from '@playwright/test';

/**
 * Кнопка «Подати: <період>», налаштована на ВКАЗАНИЙ період (D-441, AN-128).
 *
 * ⛔ З D-441 «Подати» подає НАЙРАНІШИЙ неподаний період у стані Open/Grace, а не відкритий на екрані:
 * на стенді, коли поточний місяць Open, а попередній ще в Grace (політика `ECR-Standard`: Grace з 15-го дня
 * після кінця місяця до 45-го), кнопка подала б попередній місяць. Прогони, що перевіряють подання
 * ВІДКРИТОГО періоду, вибирають його явно — тим самим вибором ▾, яким користується оператор.
 *
 * @param page Сторінка документа.
 * @param periodKey Період, який має подати кнопка.
 * @param options `keyboard` — вибір лише клавіатурою (прохід `keyboardPath.spec.ts`).
 * @returns Кнопка подання, що подасть `periodKey`.
 */
export async function chooseSubmitPeriod(
  page: Page,
  periodKey: number,
  options: { readonly keyboard?: boolean } = {},
): Promise<Locator> {
  const submit = page.getByTestId('document-submit');
  // ✎ P-1204-ACTION-BAR-A: річний документ — місяць вибирають ОДИН раз зверху, а не ▾ біля «Подати»; ✎ doc-header-redesign:
  // смужкою місяців шапки (доти — меню «Month: …»). Кнопка подання є лише для вибраного місяця, тож спершу дочекатися або
  // її, або смужки.
  const monthStrip = page.getByTestId('document-month-strip');
  await expect(submit.or(monthStrip).first(), 'у шапці немає кнопки подання').toBeVisible({ timeout: 30_000 });

  const wanted = String(periodKey);
  if ((await submit.count()) > 0 && (await submit.getAttribute('data-period-key')) === wanted) return submit;

  if ((await monthStrip.count()) > 0) {
    await monthStrip.locator(`[data-action-month="${wanted}"]`).click();
    await expect(submit, `місяць ${wanted} не серед доступних для подання`).toHaveAttribute('data-period-key', wanted, { timeout: 10_000 });

    return submit;
  }

  // ✎ doc-head-a2 (макет A″, вада 8): ▾ біля «Подати» прибрано — інший місяць вибирають у «More» → «Submit another month».
  const pick = page.getByTestId('document-more');
  const item = page.locator(`[data-testid="document-submit-pick"][data-period-key="${wanted}"]`);
  await expect(pick, 'немає «More» у шапці').toBeVisible({ timeout: 10_000 });

  if (options.keyboard === true) {
    await pick.focus();
    await page.keyboard.press('Enter');
    await expect(item, `період ${wanted} не серед доступних для подання (меню «More» з клавіатури)`).toBeVisible({ timeout: 10_000 });
    // ⚠ Фокус на пункт — так само програмно, як `expectFocusRing` ставить його на кнопки проходу;
    // активація — клавішею.
    await item.focus();
    await expect(item, 'пункт періоду не приймає фокус').toBeFocused();
    await page.keyboard.press('Enter');
  } else {
    await pick.click();
    await expect(item, `період ${wanted} не серед доступних для подання`).toBeVisible({ timeout: 10_000 });
    await item.click();
  }

  await expect(submit, 'кнопка не перейшла на вибраний період').toHaveAttribute('data-period-key', wanted);

  return submit;
}

/**
 * ✎ UAT-p3 №1: «Подати: <місяць>» спершу питає (як Approve / Return for edits) — підтвердження в діалозі.
 *
 * @param page Сторінка документа.
 * @param options `keyboard` — фокус на «Submit» діалогу й Enter (прохід `keyboardPath.spec.ts`).
 * @returns Діалог підтвердження (уже закривається).
 */
export async function confirmSubmit(page: Page, options: { readonly keyboard?: boolean } = {}): Promise<Locator> {
  const dialog = page.getByRole('dialog');
  await expect(dialog, 'подання не спитало підтвердження').toBeVisible({ timeout: 15_000 });
  const confirm = dialog.getByRole('button', { name: /^(Submit|Подать|Подати|Тапсыру)$/ });

  if (options.keyboard === true) {
    await confirm.focus();
    await page.keyboard.press('Enter');
  } else {
    await confirm.click();
  }

  return dialog;
}

/** Клік «Подати: <місяць>» і підтвердження в діалозі (UAT-p3 №1). */
export async function submitAndConfirm(page: Page, submit: Locator): Promise<void> {
  await submit.click();
  await confirmSubmit(page);
}
