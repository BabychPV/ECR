import type { Locator, Page } from '@playwright/test';

/**
 * Вибір опції в `Select` Mantine — не в рідному `<select>`, тож `selectOption` тут не працює
 * (✎ integ-fx-ui-menus-header, A-17: фільтри переліку документів стали `Select`).
 *
 * Поле — `textbox` (лише для читання, коли без пошуку); список — `listbox` у порталі, закриті списки сусідніх полів
 * приховані й у пошук ролі не потрапляють, тож опція однозначна.
 */
export async function pickOption(page: Page, field: Locator, option: string | RegExp): Promise<void> {
  await field.click();
  await page.getByRole('option', { name: option, exact: typeof option === 'string' }).click();
}
