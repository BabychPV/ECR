import { expect, test, type Page } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/**
 * F362: every tab of the inspector is a thing of its own: a name and its count belong together, the next name stands at least twice as far
 * off, and the open tab is told by its line, weight and background. Made-up data in the browser (`documentWorld.ts`), no stand is needed.
 */
test.setTimeout(400_000);

const world: DocumentWorld = {
  sheet: { en: 'Fuel', ru: 'Топливо', kz: 'Отын' },
  table: { en: 'Fuel by month', ru: 'Топливо по месяцам', kz: 'Айлар бойынша отын' },
  year: false,
  submittedBy: 'Person',
  columns: [{ code: 'NAME', header: 'Name', dataType: 'String' }, { code: 'VAL', header: 'Value', dataType: 'Decimal', scale: 2 }],
  rows: Array.from({ length: 5 }, (_, i) => ({ cells: { NAME: `Boiler ${String(i + 1)}`, VAL: String(i) } })),
};
const finding = (index: number): Record<string, unknown> => ({
  severity: 'Error', ruleCode: `R${String(index)}`, message: `Value ${String(index)} is over the limit`, tableDefId: 1, rowKey: `r0000${String((index % 5) + 1)}`, columnCode: 'VAL', blocksSave: false,
});

interface Measured {
  readonly value: string;
  readonly active: boolean;
  readonly left: number;
  readonly right: number;
  readonly inner: number | null;
  readonly weight: number;
  readonly background: string;
  readonly line: string;
}

/** The names and the counts as they are drawn: edges of the text, not of the box around it. */
async function measure(page: Page): Promise<{ readonly tabs: readonly Measured[]; readonly wrong: readonly string[] }> {
  return page.locator('.ecr-insp-tabs [role="tablist"]').evaluate((list) => {
    const wrong: string[] = [];
    const own = list.getBoundingClientRect();
    const tabs = [...list.querySelectorAll<HTMLElement>('[role="tab"]')].map((tab) => {
      const count = tab.querySelector<HTMLElement>('.mantine-Badge-root');
      const walker = document.createTreeWalker(tab, NodeFilter.SHOW_TEXT);
      let name: DOMRect | null = null;
      for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
        if (count?.contains(node) === true || (node.textContent ?? '').trim() === '') continue;
        const range = document.createRange();
        range.selectNodeContents(node);
        name ??= range.getBoundingClientRect();
      }
      if (name === null) throw new Error('a tab without a name');
      const badge = count?.getBoundingClientRect() ?? null;
      const label = count?.querySelector('.mantine-Badge-label');
      if (label != null && label.scrollWidth > label.clientWidth + 1) wrong.push(`the count ${label.textContent ?? ''} is cut`);
      const style = getComputedStyle(tab);
      const box = tab.getBoundingClientRect();
      const active = tab.getAttribute('aria-selected') === 'true';
      if (active && (box.left < own.left - 1 || box.right > own.right + 1)) wrong.push('the open tab is out of the strip');
      if (active && list.hasAttribute('data-edge-left') && name.left < own.left + 28) wrong.push('the name of the open tab fades');
      if (active && list.hasAttribute('data-edge-right') && (badge?.right ?? name.right) > own.right - 28) wrong.push('the end of the open tab fades');
      if (Math.abs(box.top - own.top) > 2) wrong.push(`${tab.textContent ?? ''} went to another line`);

      return {
        value: tab.textContent ?? '', active, left: name.left, right: badge?.right ?? name.right, inner: badge === null ? null : badge.left - name.right,
        weight: Number(style.fontWeight), background: style.backgroundColor, line: `${style.borderBottomWidth} ${style.borderBottomColor}`,
      };
    });
    // What does not fit is reached by scrolling, never lost.
    if (list.scrollWidth > list.clientWidth + 1 && getComputedStyle(list).overflowX !== 'auto') wrong.push('tabs behind the edge cannot be scrolled to');

    return { tabs, wrong };
  });
}

function judge(found: Awaited<ReturnType<typeof measure>>): string[] {
  const wrong = [...found.wrong];
  const inner = Math.max(...found.tabs.map((tab) => tab.inner ?? 0), 4);
  found.tabs.forEach((tab, index) => {
    const next = found.tabs[index + 1];
    if (next !== undefined && next.left - tab.right < inner * 2) {
      wrong.push(`"${tab.value}" and "${next.value}": ${(next.left - tab.right).toFixed(1)} px apart, a name and its count ${inner.toFixed(1)}`);
    }
  });
  const open = found.tabs.find((tab) => tab.active);
  for (const tab of found.tabs) {
    if (open === undefined || tab.active) continue;
    if (tab.weight >= open.weight) wrong.push(`"${open.value}" is open and not heavier than "${tab.value}"`);
    if (tab.background === open.background) wrong.push(`"${open.value}" is open on the background of "${tab.value}"`);
    if (tab.line === open.line) wrong.push(`"${open.value}" is open without a line of its own`);
  }

  return wrong;
}

for (const language of ['en', 'ru', 'kz'] as const) {
  for (const scheme of ['light', 'dark'] as const) {
    test(`inspectorTabs: ${language}, ${scheme}: the tabs stand apart and the open one is seen`, async ({ page }, info) => {
      await page.addInitScript((value) => {
        localStorage.setItem('mantine-color-scheme-value', value);
      }, scheme);
      await page.setViewportSize({ width: 1366, height: 768 });
      let issues = 1;
      let notes = false;
      await openDocument(page, world, language);
      await page.route(/\/validation(\?|$)/, (route) =>
        route.fulfill({ json: { documentId: 1, periodKey: 202_601, runAt: '2026-02-03T08:00:00Z', validated: true, messages: Array.from({ length: issues }, (_, i) => finding(i)) } }),
      );
      await page.route(/\/cells-changed-since-submission/, (route) =>
        route.fulfill({
          json: { cells: notes ? [{ tableCode: 'T1', rowKey: 'r00001', columnCode: 'VAL', submittedValue: '7', source: null }] : [], moreCells: false, resultsNotCompared: notes ? 435 : 0 },
        }),
      );
      for (const [count, withNotes] of [[1, false], [49, true], [150, true]] as const) {
        issues = count;
        notes = withNotes;
        for (const width of [320, 280]) {
          await page.evaluate((value) => {
            localStorage.setItem('ecr.inspector.width', String(value));
          }, width);
          for (const open of withNotes ? ['issues', 'status'] : ['history']) {
            await page.goto(`/documents/9001?panel=${open}`);
            await expect(page.locator('[data-inspector-count]')).toHaveText(String(count), { timeout: 100_000 });
            await expect(page.locator('[data-inspector-status-count]')).toHaveCount(withNotes ? 1 : 0);
            for (const window of [1366, 1600]) {
              await page.setViewportSize({ width: window, height: 768 });
              await page.waitForTimeout(400);
              const where = `${language} ${scheme} ${String(window)} panel ${String(width)}, ${String(count)}, ${open}`;
              await page.locator('aside.ecr-insp').screenshot({ path: info.outputPath(`${where.replace(/[ ,]+/g, '-')}.png`) });
              expect.soft(judge(await measure(page)), where).toEqual([]);
            }
          }
        }
      }

      // Messages: sentences of different subjects are items with room between them.
      const items = await page.getByTestId('since-submission-details').evaluate((box) =>
        [...box.children].map((item) => {
          const range = document.createRange();
          range.selectNodeContents(item);
          const text = range.getBoundingClientRect();

          return { top: text.top, bottom: text.bottom };
        }),
      );
      expect(items.length).toBe(3);
      items.slice(1).forEach((item, index) => {
        expect.soft(item.top - (items[index]?.bottom ?? 0), `message ${String(index + 2)} stands off the one before`).toBeGreaterThanOrEqual(8);
      });

      // By keyboard: the ring is seen, and the tab that gets the focus is in sight.
      await page.locator('.ecr-insp-tabs [role="tab"][aria-selected="true"]').focus();
      await page.keyboard.press('Home');
      await page.keyboard.press('End');
      const ring = await page.locator('.ecr-insp-tabs [role="tab"]:focus-visible').evaluate((tab) => getComputedStyle(tab).outlineStyle);
      expect(ring).not.toBe('none');
      expect.soft((await measure(page)).wrong, 'after End').toEqual([]);
    });
  }
}
