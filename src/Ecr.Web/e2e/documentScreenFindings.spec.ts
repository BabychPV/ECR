import { expect, test } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/** Findings of a tester over the page of a document, in a real browser with made-up data (`documentWorld.ts`): no stand is needed. */
test.setTimeout(240_000);

const names = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
const boilers: DocumentWorld = {
  sheet: { en: 'Fuel use of boilers', ru: 'Расход топлива котлов', kz: 'Қазандықтардың отын шығыны' },
  table: { en: 'Fuel by month', ru: 'Топливо по месяцам', kz: 'Айлар бойынша отын' },
  year: true,
  stale: true,
  columns: [{ code: 'NAME', header: 'Boiler', dataType: 'String' }, ...names.map((header, i) => ({ code: `M${String(i + 1)}`, header, dataType: 'Decimal', scale: 1, isMonthColumn: true, monthNumber: i + 1 }))],
  rows: Array.from({ length: 30 }, (_, i) => ({ cells: { NAME: `Boiler ${String(i + 1)}`, M1: String(i) } })),
  header: [{ code: 'AREA', label: 'Area', dataType: 'String', value: 'West' }, { code: 'PERMIT', label: 'Permit Number', dataType: 'Lookup', value: 31, lookupRegistryDefId: 8 }],
  registries: { PRM_AIR: { id: 8, entries: [{ id: 31, code: 'X-000031', display: '0014', typeCode: 'AIR', typeName: 'Air' }] } },
};

for (const language of ['en', 'ru', 'kz'] as const) {
  for (const submittedBy of [undefined, 'Aleksandra Konstantinopolskaya'] as const) {
    test(`${language}${submittedBy === undefined ? '' : ', a month that waits for a decision'}: the row of actions keeps the sheet and the month`, async ({ page }, info) => {
      await page.setViewportSize({ width: 1366, height: 768 });
      await openDocument(page, submittedBy === undefined ? boilers : { ...boilers, submittedBy }, language);
      for (const panel of [false, true]) {
        if (panel) await page.locator('[data-inspector-issues]').first().click();
        for (const width of [1366, 1600]) {
          await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
          await page.waitForTimeout(500);
          const name = `document-${language}-${submittedBy === undefined ? 'draft' : 'decide'}${panel ? '-issues' : ''}-${String(width)}`;
          await page.screenshot({ path: info.outputPath(`${name}.png`) });
          await expect.soft(page.getByTestId('document-head-month'), name).toBeVisible();
          await expect.soft(page.getByTestId('document-head-sheet'), name).toBeVisible();
          console.log(name, await page.locator('.ecr-doc-left').getAttribute('data-fit'), await page.getByTestId('document-head-sheet').evaluate((e) => [e.clientWidth, e.scrollWidth]));
        }
      }
    });
  }
}

/** Whether the text of an element stands in full: nothing cut by itself or by a box around it, and nothing lies over it. */
const whole = (element: Element): boolean => {
  const own = element.getBoundingClientRect();
  const over = document.elementFromPoint(own.right - 2, own.top + own.height / 2);
  for (let box: Element | null = element; box !== null; box = box.parentElement) {
    const outer = box.getBoundingClientRect();
    if (getComputedStyle(box).overflowX !== 'visible' && (own.right > outer.right + 1 || own.left < outer.left - 1)) return false;
  }
  return element.scrollWidth <= element.clientWidth + 1 && over !== null && (element.contains(over) || over.contains(element));
};

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`${language}: every control beside the name of a table stands by itself`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1366, height: 768 });
    await openDocument(page, boilers, language);
    for (const panel of [false, true]) {
      if (panel) {
        await page.evaluate(async (store) => {
          const { publishNotice } = (await import(/* @vite-ignore */ store)) as { publishNotice: (notice: object) => void };
          publishNotice({ id: 'one', priority: 1, blocking: false, render: () => 'A message' });
        }, '/src/features/documents/notices/noticeStore.ts');
        await page.locator('[data-inspector-issues]').first().click();
        const tabs = page.locator('.ecr-insp [role="tab"]');
        await expect(tabs).toHaveCount(4);
        const boxes = await Promise.all((await tabs.all()).map((tab) => tab.boundingBox()));
        expect.soft(new Set(boxes.map((box) => Math.round(box?.y ?? 0))).size, 'the tabs of the panel on one line').toBe(1);
        expect.soft(await tabs.evaluateAll((all) => all.filter((tab) => tab.getBoundingClientRect().height > 40).map((tab) => tab.textContent))).toEqual([]);
      }
      for (const width of [1366, 1600]) {
        await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
        await page.waitForTimeout(500);
        const name = `table-row-${language}${panel ? '-issues' : ''}-${String(width)}`;
        await page.screenshot({ path: info.outputPath(`${name}.png`) });
        const bar = page.locator('[data-table-slot][data-table-selected="true"] > div').first();
        const controls = bar.locator('a:visible, button:visible, a:visible .mantine-Button-label');
        const cut: string[] = [];
        let right = 0;
        for (const control of await controls.all()) {
          const box = await control.boundingBox();
          if (box === null) continue;
          if (!(await control.evaluate(whole)) || box.x < right - 1 - (await control.evaluate((e) => (e.matches('.mantine-Button-label') ? 1e4 : 0)))) cut.push((await control.getAttribute('aria-label')) ?? (await control.innerText()));
          right = box.x + box.width;
        }
        expect.soft(cut, name).toEqual([]);
      }
    }
  });
}

const contracts: DocumentWorld = {
  ...boilers,
  sheet: { en: 'Water taken from wells and the river', ru: 'Забор воды из скважин и реки', kz: 'Ұңғымалар мен өзеннен алынған су' },
  table: { en: 'Water', ru: 'Вода', kz: 'Су' },
  submittedBy: 'Person',
  columns: [{ code: 'NAME', header: 'Well', dataType: 'String' }, ...names.map((header, i) => ({ code: `Q${String(i + 1)}`, header, dataType: 'Decimal', scale: 0, widthPx: 80, isMonthColumn: true, monthNumber: i + 1 }))],
  header: Array.from({ length: 14 }, (_, i) => ({ code: `F${String(i + 1)}`, label: `Condition ${String(i + 1)}`, dataType: 'String', value: `Value ${String(i + 1)}` })),
};

for (const [key, world] of Object.entries({ boilers: { ...boilers, header: contracts.header }, contracts })) {
  test(`${key}: an open header of the document leaves the rows of the table`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    const grid = await openDocument(page, world as DocumentWorld, 'en');
    await page.getByTestId('document-header-toggle').click();
    for (const width of [1600, 1366]) {
      await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
      await page.waitForTimeout(800);
      await page.screenshot({ path: info.outputPath(`header-open-${key}-${String(width)}.png`) });
      const rows = await grid.evaluate((element) => (element.querySelector('.vertical-inner') ?? element).clientHeight);
      console.log(key, width, rows);
      expect.soft(rows, `rows at ${String(width)}`).toBeGreaterThanOrEqual(width === 1600 ? 195 : 150);
    }
    const broken = await grid.locator('.ecr-header-name').evaluateAll((elements) => elements.filter((element) => {
      const text = element.ownerDocument.createTreeWalker(element, NodeFilter.SHOW_TEXT).nextNode();
      if (text === null || /\s/.test(text.textContent ?? '')) return false;
      const range = element.ownerDocument.createRange();
      range.selectNodeContents(text);
      return new Set([...range.getClientRects()].map((r) => Math.round(r.top))).size > 1;
    }).map((element) => element.textContent));
    expect.soft(broken).toEqual([]);
  });
}

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`${language}: the mark of a closed month says what happened in it`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1366, height: 768 });
    await openDocument(page, { ...boilers, closedMarks: [{ periodKey: 202603, kind: 'month', causePeriodKey: null }, { periodKey: 202604, kind: 'yearTotal', causePeriodKey: 202609 }, { periodKey: 202606, kind: 'yearTotal', causePeriodKey: null }] }, language);
    for (const month of [3, 4, 5, 6]) {
      await page.locator(`[data-action-month="${String(202600 + month)}"]:visible`).first().click();
      for (const width of [1366, 1600]) {
        await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
        await page.waitForTimeout(500);
        await page.screenshot({ path: info.outputPath(`mark-${language}-${String(month)}-${String(width)}.png`) });
        const mark = page.locator('[data-recalculated-after-input-closed]:visible');
        await expect.soft(mark, `month ${String(month)}`).toHaveCount(month === 5 ? 0 : 1);
        await expect.soft(page.getByTestId('document-head-sheet'), `month ${String(month)}, ${String(width)}`).toBeVisible();
        if (month === 5) continue;
        await expect.soft(mark).toHaveAttribute('data-recalculated-after-input-closed', month === 3 ? 'month' : 'yearTotal');
        console.log(language, month, width, await mark.innerText(), await mark.evaluate(whole));
      }
    }
  });
}
