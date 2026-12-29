import { expect, type Locator, type Page } from '@playwright/test';

/**
 * ✎ DOCUX L7: повідомлення екрана документа — рядок над сіткою (найважливіше + «+N more») і повний вміст у вкладці
 * Status інспектора. Специфікаціям, що працюють із ПОВНИМ блоком (кнопки всередині смуги виконавця, перелік рядків поділу),
 * спершу треба відкрити Status: «Details» рядка, якщо повідомлення в рядку видно, інакше «+N more».
 */
const DetailsName = /^(Details|Подробнее|Толығырақ)$/;

export async function openNoticeDetails(page: Page, rowTestId: string, timeout = 30_000): Promise<void> {
  const row = page.getByTestId(rowTestId).first();
  const more = page.getByTestId('document-notice-more');
  await expect(row.or(more).first(), `повідомлення ${rowTestId} немає ні в рядку, ні за «+N more»`).toBeVisible({ timeout });

  if (await row.isVisible()) {
    await row.getByRole('button', { name: DetailsName }).click();
  } else {
    await more.click();
  }
  await expect(page.getByTestId('document-notice-list')).toBeVisible({ timeout: 15_000 });
}

/**
 * ✎ D-584 (людина 28.11): проблеми розрахунку — пункти вкладки Issues інспектора (смуги-матриці над сіткою більше немає).
 * Технічні панелі місяців (формули, коди, кроки; право `Calculation.View`) — у «Details» пункту розрахунку. Відкрити
 * Issues, за потреби — «Whole document», і «Details» першого пункту розрахунку (чи джерела HSE400).
 */
export async function revealCalcPanels(page: Page): Promise<void> {
  const trigger = page.locator('[data-inspector-issues]');
  await expect(trigger, 'кнопки Issues немає').toBeVisible({ timeout: 60_000 });
  const aside = page.locator('aside[data-inspector="issues"]');
  if (!(await aside.isVisible())) await trigger.click();
  await expect(aside).toBeVisible({ timeout: 15_000 });
  // Lines that say everything at once (approved months whose data has changed) have no details and may stand first.
  const item = aside.locator('[data-issue-kind="calc"], [data-issue-kind="source"]').filter({ has: page.locator('[data-issue-details]') }).first();
  if (!(await item.isVisible())) {
    const whole = aside.getByTestId('issues-scope').getByText(/^(Whole document|Весь документ|Бүкіл құжат)/);
    if (await whole.isVisible()) await whole.click();
  }
  await expect(item, 'пункту проблем розрахунку в Issues немає').toBeVisible({ timeout: 60_000 });
  const details = item.locator('[data-issue-details]');
  if ((await details.getAttribute('aria-expanded')) === 'false') await details.click();
  await expect(page.getByTestId('document-calc-issues').first()).toBeVisible({ timeout: 30_000 });
}

/**
 * Відкриває вкладку Issues і чекає, поки перелік ЗАВАНТАЖЕНО (список або порожній стан цього аркуша/документа) — без вимоги
 * пункту. Для доказу ВІДСУТНОСТІ проблем: нуль після цього — не порожній збіг, бо панель реально відкрита й відрендерена.
 * Повертає aside інспектора.
 */
export async function openIssuesPanel(page: Page): Promise<Locator> {
  const trigger = page.locator('[data-inspector-issues]');
  await expect(trigger, 'кнопки Issues немає').toBeVisible({ timeout: 60_000 });
  const aside = page.locator('aside[data-inspector="issues"]');
  if (!(await aside.isVisible())) await trigger.click();
  await expect(aside).toBeVisible({ timeout: 15_000 });
  const list = aside.locator('[data-inspector-issues-list]');
  await expect(list, 'перелік Issues не завантажився').toBeVisible({ timeout: 60_000 });
  const whole = aside.getByTestId('issues-scope').getByText(/^(Whole document|Весь документ|Бүкіл құжат)/);
  if (await whole.isVisible()) await whole.click();
  await expect(list.locator('[data-issues-empty], [data-issue-kind]').first(), 'у переліку Issues ні порожнього стану, ні пунктів').toBeVisible({ timeout: 30_000 });

  return aside;
}
