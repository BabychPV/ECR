import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';

/*
 * ✎ fx-sheet-name-shrink-january (тестер b91, doc 96, січень): у тісному рядку 2 назва аркуша стискалася до «S» і впиралась
 * у період — «SJanuary 2026». Правило: назва зберігає читабельний мінімум (трикрапка + title), між назвою й періодом є
 * ВИДИМИЙ роздільник, нічого не перекривається, один рядок; 1366 і 1600.
 * Розкладка перевіряється на розмітці `MonthHead` + справжньому `docHead.css` (без стенда: стенд тут не потрібен).
 */
const css = readFileSync(join(process.cwd(), 'src', 'features', 'documents', 'header', 'docHead.css'), 'utf8');

const names = [
  { label: 'long name, short period (doc 96 January case)', sheet: 'Stationary combustion sources and flaring (copy 2)', period: 'May 2026' },
  { label: 'another long name, long period', sheet: 'Dust Producing Activities Extended Monitoring Sheet', period: 'September 2026' },
  { label: 'short name', sheet: 'Water', period: 'January 2026' },
];

for (const width of [1366, 1600]) {
  for (const c of names) {
    test(`docHeadSheetName: ${c.label} at ${String(width)}: readable name + visible separator, no overlap`, async ({ page }) => {
      await page.setViewportSize({ width, height: 700 });
      // Тісний ряд 2: усе інше (чип, хто/коли, термін, дії) забирає місце; заголовку лишається ~ період + 150 px.
      const html = `<style>${css}
        body{margin:0;font:14px sans-serif}
        .row{display:flex;align-items:center;width:${String(width)}px}
        .rest{flex:none;width:calc(100% - 190px)}
      </style>
      <div class="row"><div style="flex:0 1 auto;min-width:0;display:flex"><span class="ecr-head-title" data-testid="document-head-title">
        <span class="ecr-head-sheet-wrap" title="${c.sheet}" style="--ecr-sheet-min:${String(Math.min(c.sheet.length, 6))}ch"><span class="ecr-head-sheet" data-testid="document-head-sheet" title="${c.sheet}">${c.sheet}</span><span class="ecr-head-sheet-sep"> · </span></span>
        <span class="ecr-head-month" data-testid="document-head-month">${c.period}</span></span></div><div class="rest"></div></div>`;
      await page.setContent(html);
      const m = await page.evaluate(() => {
        const r = (s: string) => document.querySelector(s)!.getBoundingClientRect();
        const sheet = document.querySelector<HTMLElement>('.ecr-head-sheet')!;
        const sep = r('.ecr-head-sheet-sep');
        const wrap = r('.ecr-head-sheet-wrap');
        return {
          sheet: r('.ecr-head-sheet'), sep, wrap, month: r('.ecr-head-month'), title: r('.ecr-head-title'),
          sheetClipped: sheet.scrollWidth > sheet.clientWidth,
        };
      });
      const nameChars = c.sheet.length;
      // Читабельний мінімум назви (≥ ~5 символів ≈ 40 px), якщо назва довша за це.
      if (nameChars > 12) expect(m.sheet.width, 'name keeps a readable minimum').toBeGreaterThanOrEqual(40);
      // Роздільник повністю всередині видимої частини (не обрізаний) і між назвою та періодом.
      expect(m.sep.width, 'separator has width').toBeGreaterThan(3);
      expect(m.sep.right, 'separator not clipped by the wrapper').toBeLessThanOrEqual(m.wrap.right + 0.5);
      expect(m.sep.left, 'separator after the name').toBeGreaterThanOrEqual(m.sheet.right - 0.5);
      expect(m.month.left, 'period after the separator').toBeGreaterThanOrEqual(m.sep.right - 0.5);
      expect(m.month.right).toBeLessThanOrEqual(m.title.right + 0.5);
      expect(m.title.height, 'one line').toBeLessThan(28);
      if (nameChars > 30) expect(m.sheetClipped, 'long name ends with an ellipsis').toBe(true);
      await page.screenshot({ path: join(process.env['SHEET_NAME_SHOTS'] ?? 'test-results', `sheet-name-${String(width)}-${String(c.sheet.length)}.png`), clip: { x: 0, y: 0, width, height: 40 } });
    });
  }
}
