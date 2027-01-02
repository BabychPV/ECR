import { expect, test } from '@playwright/test';
import { Empty, user, whole } from './badges';
import { serveWorld } from './gridWorld';

/**
 * The marks in the list of registries are read whole, and F430: Esc closes a menu while the focus is on its button. Made-up answers of the
 * server in the browser (`gridWorld.ts`), no stand is needed.
 */
const field = (id: number): Record<string, unknown> => ({
  id, code: `F${String(id)}`, dataType: 'String', isRequired: false, isScopeField: false, lookupRegistryDefId: null, nameL10n: { values: { en: `Field ${String(id)}` } },
});
const Registries = Array.from({ length: 6 }, (_, index) => ({
  id: index + 1, code: `LONG_CODE_OF_A_REGISTRY_THAT_TAKES_THE_WIDTH_${String(index)}`, nameL10n: { values: { en: `A registry with quite a long name, number ${String(index)}` } },
  fields: [field(1), field(2)], isTemporal: true, isHierarchical: index % 2 === 0, sourceKind: index % 3 === 0 ? 'External' : 'Local',
  entryCount: 12_345, usedInColumns: 17, dataChangedAt: '2026-12-31T10:00:00Z', hasDraft: index % 2 === 1,
}));

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`registryTraits: the marks of the registries are whole (${language})`, async ({ page }, info) => {
    test.setTimeout(240_000);
    await serveWorld(page, Empty, language, (at) => {
      if (at === '/me') return { ...user(language), permissions: ['Registry.View', 'Registry.Manage'] };
      if (at === '/registries') return Registries;

      return undefined;
    });
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto('/admin/registries');
      const marks = page.locator('[data-registry-trait]');
      await expect(marks.first()).toBeVisible({ timeout: 100_000 });
      await page.screenshot({ path: info.outputPath(`registries-${language}-${String(width)}.png`) });
      // A name in two lines starts where the code under it starts.
      const names = await page.locator('[data-registry-open]').evaluateAll((elements) => elements.map((element) => getComputedStyle(element).textAlign));
      expect.soft(names.filter((align) => align === 'center'), `${language}, ${String(width)} px: centred names`).toEqual([]);
      await whole(marks, `${language}, ${String(width)} px`);
      expect.soft(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), `${language}, ${String(width)} px: the page scrolls sideways`).toBeLessThanOrEqual(0);
    }

    // F430: in a real browser, where the focus goes into the menu only after it has opened.
    const button = page.locator('header [aria-haspopup="menu"]').first();
    await button.click();
    await expect(button).toHaveAttribute('aria-expanded', 'true');
    await button.focus();
    await page.keyboard.press('Escape');
    await expect(button).toHaveAttribute('aria-expanded', 'false');
    await expect(button).toBeFocused();
  });
}
