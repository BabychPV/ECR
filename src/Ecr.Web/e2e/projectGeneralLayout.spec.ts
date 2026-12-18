import { expect, test, type Page } from '@playwright/test';
import { createMultiSheetDocument, Operator, signIn } from './multiSheet';

/**
 * ✎ project-general-ui (макет `docs/design/hybrid/project-settings`, людина 18.12): вкладка General проєкту — групи
 * компактних рядків. Проти РЕАЛЬНОГО стенда (workflow `e2e-stand`, `-Grep "Project General layout"`): рядки на місці,
 * без горизонтальної прокрутки на 1366×768 і 1600×900 у світлій і темній темі, без серйозних порушень axe; знімки —
 * вкладення прогону (UX-чекліст `gates/ref/08`). Діалог «Change window…» — пояснення живе в ньому, а не на сторінці.
 * ⛔ Без стенда файл ПАДАЄ (`globalSetup.ts`), а не пропускається (honesty-guard).
 */

const Sizes = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;

async function setScheme(page: Page, scheme: 'light' | 'dark'): Promise<void> {
  const html = page.locator('html');
  const menu = page.getByRole('button', { name: new RegExp(Operator.user, 'i') }).first();
  await expect(menu).toBeVisible({ timeout: 30_000 });
  if ((await html.getAttribute('data-mantine-color-scheme')) !== scheme) {
    await menu.click();
    await page.getByText(scheme === 'dark' ? 'Dark' : 'Light', { exact: true }).first().click();
    await page.keyboard.press('Escape');
  }
  await expect(html).toHaveAttribute('data-mantine-color-scheme', scheme, { timeout: 15_000 });
}

async function seriousAxe(page: Page): Promise<string[]> {
  await page.addScriptTag({ path: 'node_modules/axe-core/axe.min.js' });

  return page.evaluate(async () => {
    type Run = { violations: { id: string; impact: string | null; nodes: { target: unknown[] }[] }[] };
    const axe = (window as unknown as { axe: { run: (c: unknown, o: object) => Promise<Run> } }).axe;
    const result = await axe.run(document, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa'] } });

    return result.violations
      .filter((v) => v.impact === 'critical' || v.impact === 'serious')
      .flatMap((v) => v.nodes.map((n) => `${v.id}: ${String(n.target.join(' '))}`));
  });
}

test.describe('Project General layout', () => {
  test('General tab is grouped compact rows; every size and theme fits, no serious axe', async ({ page }, testInfo) => {
    await signIn(page);
    const { documentId, periodKey } = await createMultiSheetDocument(page, 1, 1);
    const response = await page.request.get(`/api/v1/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
    const card = (await response.json()) as { projectId: number };

    await page.goto(`/projects/${String(card.projectId)}/general`);
    await expect(page.locator('[data-setting-row="current-period"]')).toBeVisible({ timeout: 60_000 });
    await expect(page.locator('[data-setting-row="window"]')).toBeVisible();
    await expect(page.locator('[data-setting-row="time-zone"]')).toBeVisible();
    await expect(page.locator('[data-settings-group]').first()).toBeVisible();
    // Довгих пояснень на сторінці немає: у рядках лише «?» (текст — у прихованому описі й у діалозі).
    await expect(page.locator('[data-current-period-explain]')).toHaveCount(0);

    for (const scheme of ['light', 'dark'] as const) {
      await setScheme(page, scheme);
      for (const size of Sizes) {
        await page.setViewportSize(size);
        await expect(page.locator('[data-setting-row="current-period"]')).toBeVisible();
        // Межі вкладки, а не всього документа: відкрите меню теми лишає поза екраном власні шари.
        const overflow = await page.evaluate(() =>
          [...document.querySelectorAll<HTMLElement>('[data-settings-group], [data-setting-row]')].filter(
            (el) => el.scrollWidth > el.clientWidth || el.getBoundingClientRect().right > window.innerWidth,
          ).length,
        );
        expect(overflow, `${scheme} ${String(size.width)}`).toBe(0);
        // ⛔ ref\08: статус-чип не обрізається «…».
        const clipped = await page.evaluate(() =>
          [...document.querySelectorAll<HTMLElement>('[data-setting-row] .mantine-Badge-root, [data-setting-row] .mantine-Badge-label')]
            .filter((el) => el.scrollWidth > el.clientWidth)
            .map((el) => el.textContent ?? ''),
        );
        expect(clipped, `chips ${scheme} ${String(size.width)}`).toEqual([]);
        await testInfo.attach(`general-${scheme}-${String(size.width)}`, { body: await page.screenshot(), contentType: 'image/png' });
      }
    }

    expect(await seriousAxe(page)).toEqual([]);

    // Діалог дії: пояснення — тут.
    await page.setViewportSize(Sizes[0]);
    const change = page.getByRole('button', { name: /^Change window…$/ });
    if ((await change.count()) > 0) {
      await change.click();
      const dialog = page.getByRole('dialog');
      await expect(dialog.locator('[data-dialog-intro]')).toBeVisible({ timeout: 30_000 });
      await testInfo.attach('general-dialog-change-window', { body: await page.screenshot(), contentType: 'image/png' });
    }
  });
});
