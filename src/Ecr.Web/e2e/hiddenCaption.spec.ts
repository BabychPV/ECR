import { expect, test } from '@playwright/test';
import { openScene } from './gridWorld';

test.describe.configure({ timeout: 180_000 });

/** The name of a table that is only for a screen reader takes no place on the screen. Drawn without a server (`scenes.tsx`). */
test('the hidden caption of a table is not seen', async ({ page }) => {
  await openScene(page, 'hiddenCaptions');
  await expect(page.getByRole('table')).toHaveCount(2, { timeout: 60_000 });
  for (const name of ['Made-up projects', 'Made-up permit']) {
    const table = page.getByRole('table', { name });
    await expect(table).toBeVisible();
    const caption = table.locator('caption');
    const height = await caption.evaluate((element) => element.getBoundingClientRect().height);
    expect(height, `${name}: the caption takes a place`).toBe(0);
    const text = await caption.getByText(name, { exact: true }).evaluate((element) => {
      const { width } = element.getBoundingClientRect();
      return { width, clip: getComputedStyle(element).clip };
    });
    expect(text, `${name}: the text is seen`).toEqual({ width: 1, clip: 'rect(0px, 0px, 0px, 0px)' });
  }
});
