import { expect, test } from '@playwright/test';
import { Empty, user } from './badges';
import { serveWorld } from './gridWorld';

/**
 * F400: the list, the card and the keyboard of the script editor in a real browser. Of the private parts of Monaco only
 * `scriptEditorKeys.ts` knows, and this guards them. Made-up answers of the server (`gridWorld.ts`), no stand is needed.
 */
const names = { en: 'Lakes of the north', ru: 'Озёра севера', kz: 'Солтүстік көлдері' };
const thing = (kind: string, code: string, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  address: `${kind}/${code}`, kind, code, names, ownerNames: null, grain: 'entry', time: 'none', registryCode: kind === 'registry' ? code : null,
  script: { state: 'yes', insert: `REGCOUNT("${code}", true)`, reason: null }, dataset: { state: 'join', insert: null, reason: null }, ...over,
});
const Things = [
  thing('registry', 'NORTH_LAKES'),
  thing('pi', 'DEEP_FLOW', { names: { en: 'Flow of the deep' }, grain: 'piDay', time: 'month', script: { state: 'yes', insert: 'STREAMVALUE("DEEP_FLOW", "Flow rate", period.End)', reason: 'newestOfAnyKey' } }),
  thing('result', 'OLD_RESULT', { names: { en: 'Result of the old' }, grain: 'result', script: { state: 'notYet', insert: null, reason: 'noReader' } }),
];
const column = (code: string, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  code, names: { en: `About ${code}` }, dataType: 'Number', unitCode: 'm3', isKey: false, monthNumber: null, linksTo: null, role: null, sourceName: null, perSubstance: null, ...over,
});
const outline = { tables: [], inputs: [], outputs: [], substances: [], imports: [], constants: [], functions: [], variables: [] };
const version = {
  id: 12, versionNumber: '1.0', engine: 'Script', status: 'Draft', isEditable: true, effectiveFrom: null, numericMode: 'Strict', calendarMode: 'Actual', traceLevel: 'Off', createdByUserId: 1, level: 'Configuration',
};

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`scriptSuggestions: by name, with the card, by the keyboard (${language})`, async ({ page }, info) => {
    test.setTimeout(240_000);
    let lists = 0;
    await serveWorld(page, Empty, language, (at) => {
      if (at === '/me') return { ...user(language), permissions: ['Calculation.View', 'Calculation.EditFormula', 'Registry.View'] };
      if (at === '/methodologies') return [{ id: 1, code: 'M1', nameL10n: { values: { en: 'Method' } } }];
      if (at === '/methodologies/1/versions') return [version];
      if (at.endsWith('/versions/12/script')) return { diagnostics: [], engine: 'Script', hash: 'h1', isDraft: true, outline, text: '' };
      if (at.endsWith('/versions/12/coverage')) return { inputs: [], outputs: [] };
      if (at.endsWith('/versions/12/derived-inputs')) return { fields: [] };
      if (at.endsWith('/script/validate')) return { diagnostics: [], outline, kind: null };
      if (at === '/catalogue') {
        lists += 1;
        return { items: Things, nextCursor: null, total: Things.length, notShown: 0, incomplete: false };
      }

      return undefined;
    });
    await page.route('**/api/v1/catalogue/describe', async (route) => {
      const asked = JSON.stringify(route.request().postDataJSON());
      const found = Things.filter((item) => asked.includes(`"${String(item['address'])}"`));
      await route.fulfill({
        json: found.map((item) => ({ address: item['address'], found: true, item, links: [], fields: item['kind'] === 'pi' ? [column('V', { role: 'input', sourceName: 'Flow rate' })] : [column('DEPTH')] })),
      });
    });
    await page.setViewportSize({ width: 1366, height: 800 });
    await page.goto('/admin/methodologies/1/versions/12/script');
    const editor = page.getByTestId('script-editor');
    const lines = editor.locator('.view-lines');
    const list = editor.locator('.suggest-widget');
    const card = editor.locator('.suggest-details');
    await expect(editor.locator('.monaco-editor').first()).toBeVisible({ timeout: 100_000 });
    await lines.first().click();

    // By the name in the language of the person, inside a literal: the code takes the place of everything typed there.
    const typed = names[language].slice(0, 8);
    await page.keyboard.insertText(`var a = REGCOUNT("${typed}`);
    await page.keyboard.press('ControlOrMeta+Space');
    const row = list.locator('.monaco-list-row', { hasText: 'NORTH_LAKES' });
    await expect(row, 'the registry is not offered by its name').toBeVisible({ timeout: 20_000 });
    await expect(row).toContainText(names[language]);
    await expect(card, 'the card is not shown from the first time').toBeVisible();
    await expect(card).toContainText(names[language]);
    await expect(card, 'the fields are read when the person stops at the entry').toContainText('DEPTH (m3)');
    await page.screenshot({ path: info.outputPath(`suggestions-${language}.png`) });
    await page.keyboard.press('Enter');
    await expect(lines).toContainText('REGCOUNT("NORTH_LAKES');
    await expect(lines).not.toContainText(typed);

    // The columns of a PI calculation, by their names in the source.
    await page.keyboard.press('ControlOrMeta+A');
    await page.keyboard.insertText('var a = STREAMVALUE("DEEP_FLOW", "Flow ');
    await page.keyboard.press('ControlOrMeta+Space');
    await expect(list.locator('.monaco-list-row', { hasText: 'Flow rate' })).toBeVisible({ timeout: 20_000 });
    await page.keyboard.press('Enter');
    await expect(lines).toContainText('"Flow rate');
    await expect(lines).not.toContainText('Flow Flow');

    // What cannot be used stays as a grey entry with the reason; choosing it changes nothing.
    await page.keyboard.press('ControlOrMeta+A');
    await page.keyboard.type('var a = OLD_RES'); // the list opens by itself; Ctrl+Space would now hide the card
    await expect(list.locator('.monaco-list-row', { hasText: 'OLD_RESULT' })).toBeVisible({ timeout: 20_000 });
    await expect(card, 'the card speaks of another entry').toContainText('Result of the old');
    await expect(card).not.toContainText(names[language]);
    await page.screenshot({ path: info.outputPath(`unusable-${language}.png`) });
    await page.keyboard.press('Enter');
    await expect(lines).toHaveText(/var.a.=.OLD_RES$/);

    // Escape closes the list; then Tab leaves the editor and types nothing.
    await page.keyboard.press('ControlOrMeta+Space');
    await expect(list.locator('.monaco-list-row').first()).toBeVisible({ timeout: 20_000 });
    await page.keyboard.press('Escape');
    await expect(list).toBeHidden();
    await page.keyboard.press('Tab');
    expect(await editor.evaluate((element) => element.contains(document.activeElement)), 'the focus is still in the editor').toBe(false);
    await expect(lines).toHaveText(/var.a.=.OLD_RES$/);
    expect(lists, 'the catalogue is read once').toBe(1);
  });
}
