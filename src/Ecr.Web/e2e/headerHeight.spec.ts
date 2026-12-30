import { readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, test } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/**
 * F394: the heading of a table is as high as its tallest column. A month that is approved has three lines - name, state, unit; with a larger
 * text of the page they were higher than the head, and the unit lay cut on the first row of numbers. A cell with two permits: its lines end
 * before the lock, and the dates are whole.
 *
 * First every kind of heading on a page of its own, with the styles of the package and of the product; then the page of a document with
 * made-up data (`documentWorld.ts`). No stand is needed.
 */
const Package = 'node_modules/@revolist/revogrid/dist/collection/components';
const Style = [
  `${Package}/header/revogr-header-style.css`,
  `${Package}/data/revogr-data-style.css`,
  `${Package}/revoGrid/revo-grid-style.css`,
  'src/shared/theme/tokens.css',
  'src/shared/theme/cell-states.css',
  'src/features/grid/cellEditors.css',
  'src/features/grid/headerGroups.css',
].map((file) => readFileSync(path.resolve(file), 'utf8')).join('\n');

/** Text of the page as the theme gives it (`theme.ts`: md 15 px, sm 13 px); the colours stand for its tokens. */
const Frame = `
  * { box-sizing: border-box; }
  :root { --mantine-scale: 1; --ecr-sunken: #fff; --ecr-text: #000; --ecr-border-strong: #ccc; --ecr-muted: #555; --ecr-grid-text: #000;
    --mantine-font-family-monospace: monospace; }
  html { --mantine-font-size-sm: calc(13px * var(--mantine-scale)); }
  :root[data-mantine-color-scheme='dark'] { --ecr-sunken: #222; --ecr-text: #eee; --ecr-grid-text: #eee; color-scheme: dark; }
  body { margin: 0; font-family: Arial, sans-serif; font-size: calc(15px * var(--mantine-scale)); }
  button { font: inherit; }
  revo-grid, revogr-header, revogr-data { display: block !important; min-height: 0 !important; }
  revogr-header .rgHeaderCell { left: var(--x); }`;

const Sizes = [undefined, 'large', 'xlarge'] as const;
const Names = ['Су', 'Åpril', 'Running hours of the main pump', 'Негізгі сорғының жұмыс сағаттары'];

interface Kind { readonly id: string; readonly html: (name: string) => string }

/** Every header `DocumentGrid` can draw (`columnTemplate`, `requiredHeaderParts`). */
const Kinds: readonly Kind[] = ['', 'required', 'required+count'].flatMap((need) =>
  ['', 'state', 'state button'].flatMap((state) =>
    ['', 'unit'].flatMap((unit) =>
      ['', 'late'].map((late) => ({
        id: [need, state, unit, late].filter((part) => part !== '').join(', ') || 'name',
        html: (name: string) => {
          const sr = '<span class="ecr-header-sr" hidden>, </span>';
          const parts = `<span>${name}</span>` +
            (need === '' ? '' : '<span class="ecr-header-required"> *</span>') +
            (need === 'required+count' ? '<button type="button" class="ecr-header-required-count">12</button>' : '');
          const tag = state === 'state button' ? 'button' : 'span';
          const inner = state === '' ? parts : `<span>${parts}</span>${sr}<${tag} class="ecr-header-month-status${tag === 'button' ? ' ecr-header-month-status--action' : ''}">Submitted</${tag}>`;

          return `<span class="ecr-header-name">${inner}</span>` +
            (unit === '' ? '' : `${sr}<span class="ecr-header-unit">10³ m³</span>`) +
            (late === '' ? '' : `${sr}<span class="ecr-header-late">Added after the approval</span>`);
        },
      })))));

/** Every line of every heading: as high as its letters, inside each box around it that cuts, and above the numbers. Runs in the page. */
function measureHeads(): { count: number; heights: number[]; problems: string[] } {
  const problems: string[] = [];
  const heights = new Set<number>();
  // The box of a name reaches over its line by negative margins (room for accents and tails, `cell-states.css`): its place is without them.
  const placeOf = (part: Element): { top: number; bottom: number; height: number } => {
    const { top, bottom } = part.getBoundingClientRect();
    const style = getComputedStyle(part);
    const [from, to] = [top - Math.min(0, parseFloat(style.marginTop)), bottom + Math.min(0, parseFloat(style.marginBottom))];

    return { top: from, bottom: to, height: to - from };
  };
  for (const cell of Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell'))) {
    const who = cell.dataset['who'] ?? (cell.textContent ?? '').replace(/\s+/g, ' ').trim().slice(0, 50);
    const row = (cell.parentElement as HTMLElement).getBoundingClientRect();
    heights.add(row.height);
    const line = parseFloat(getComputedStyle(cell).borderBottomWidth);
    if (Math.abs(cell.getBoundingClientRect().bottom - row.bottom) > 0.6) problems.push(`${who}: the heading ends at another height than its row`);
    const name = cell.querySelector<HTMLElement>('.ecr-header-name');
    // A name alone has one line in the middle of the head.
    if (name === null) continue;
    let text = name;
    while (text.firstElementChild !== null) text = text.firstElementChild as HTMLElement;
    let clamp = text;
    while (clamp !== name && getComputedStyle(clamp).webkitLineClamp === 'none') clamp = clamp.parentElement as HTMLElement;
    const range = document.createRange();
    range.selectNodeContents(text);
    const tops = new Set(Array.from(range.getClientRects()).map((rect) => Math.round(rect.top)));
    const lines = Math.min(tops.size, Number(getComputedStyle(clamp).webkitLineClamp) || 2);
    const pitch = parseFloat(getComputedStyle(text).fontSize) * 1.1;
    const whole: [string, HTMLElement, number][] = [['name', clamp, lines * pitch]];
    for (const [what, of] of [['state', '.ecr-header-month-status'], ['unit', '.ecr-header-unit'], ['late mark', '.ecr-header-late'], ['counter', '.ecr-header-required-count']] as const) {
      const part = cell.querySelector<HTMLElement>(of);
      if (part !== null) whole.push([what, part, what === 'counter' ? 18 : parseFloat(getComputedStyle(part).fontSize) * 1.1]);
    }
    for (const [what, part, needed] of whole) {
      const box = placeOf(part);
      if (box.height < needed - 0.6) problems.push(`${who}: the ${what} has ${box.height.toFixed(1)} of ${needed.toFixed(1)} px`);
      for (let around = part.parentElement; around !== null; around = around === cell ? null : around.parentElement) {
        if (around !== cell && getComputedStyle(around).overflowY === 'visible') continue;
        const edge = around.getBoundingClientRect();
        const bottom = around === cell ? edge.bottom - line : edge.bottom;
        if (box.top < edge.top - 0.6 || box.bottom > bottom + 0.6) {
          problems.push(`${who}: the ${what} ${box.top.toFixed(1)}-${box.bottom.toFixed(1)} is cut by ${around.className} ${edge.top.toFixed(1)}-${bottom.toFixed(1)}`);
        }
      }
    }
    const unit = cell.querySelector('.ecr-header-unit');
    if (unit !== null && placeOf(name).bottom > placeOf(unit).top + 0.6) problems.push(`${who}: the name lies on the unit`);
  }

  return { count: document.querySelectorAll('.rgHeaderCell').length, heights: [...heights], problems };
}

for (const size of Sizes) {
  for (const theme of ['light', 'dark'] as const) {
    test(`F394: no line of a column heading is cut or lies on the numbers (text ${size ?? 'normal'}, ${theme})`, async ({ page }) => {
      await page.setViewportSize({ width: 1366, height: 900 });
      const heads = Kinds.flatMap((kind) => Names.flatMap((name) => [80, 140].flatMap((width) => ['', 'ecr-header-numeric', 'ecr-hg-span ecr-hg-up-1'].map((extra) =>
        `<div class="rgHeaderCell ${extra}" data-who="${[kind.id, name, `${String(width)} px`, extra].join(' | ')}" style="width:${String(width)}px"><div class="header-content"><span class="ecr-header-two-line">${kind.html(name)}</span></div></div>`))));
      // Each heading in a row of its own over a row of numbers: they are placed by the package, one on another.
      await page.setContent(
        `<!doctype html><html data-mantine-color-scheme="${theme}"${size === undefined ? '' : ` data-ecr-text-size="${size}"`}><style>${Style}</style><style>${Frame}</style>` +
        `<revo-grid theme="compact"><revogr-header>${heads.map((head) => `<div class="header-rgRow group"></div><div class="header-rgRow">${head}</div>`).join('')}</revogr-header></revo-grid></html>`);
      await page.evaluate(() => document.fonts.ready);

      const result = await page.evaluate(measureHeads);

      expect(result.count).toBeGreaterThan(800);
      expect(result.heights, 'one height for every heading').toHaveLength(1);
      expect(result.problems, `${String(result.problems.length)} of ${String(result.count)}, head ${result.heights.join()} px\n${result.problems.slice(0, 40).join('\n')}`).toEqual([]);
    });
  }
}

const Months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October of the main and the spare pump', 'November', 'December'];
const Permits = [
  { segmentId: null, registryEntryId: 11, permit: 'DEMO-A', from: null, until: '2026-09-15', addedBy: null, addedAt: null },
  { segmentId: 5, registryEntryId: 12, permit: 'DEMO-B', from: '2026-09-16', until: null, addedBy: 'stand', addedAt: '2026-09-20T08:00:00Z' },
];
const fuel: DocumentWorld = {
  sheet: { en: 'Fuel burned', ru: 'Сожжённое топливо', kz: 'Жағылған отын' },
  table: { en: 'Fuel burned', ru: 'Сожжённое топливо', kz: 'Жағылған отын' },
  year: true,
  submittedBy: 'Stand Person',
  columns: [
    { code: 'PERMIT', header: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 8, isReadOnly: true, widthPx: 120 },
    ...Months.map((header, i) => ({ code: `M${String(i + 1)}`, header, dataType: 'Decimal', scale: 1, isMonthColumn: true, monthNumber: i + 1, unitId: 1, unitSymbol: '10³ m³' })),
  ],
  rows: Array.from({ length: 12 }, (_, i) => ({ cells: { PERMIT: 11, M1: String(i), M9: String(20 - i) } })),
  registries: { PRM_AIR: { id: 8, entries: [{ id: 11, code: 'X-11', display: 'DEMO-A' }, { id: 12, code: 'X-12', display: 'DEMO-B' }] } },
  answers: (at) => {
    if (at === '/registries') return [{ id: 8, code: 'PRM_AIR', kind: 'PermitType', nameL10n: { values: { en: 'Air' } }, isTemporal: false }];
    if (!at.endsWith('/permit-history')) return undefined;

    return {
      header: [], cellsNeedingSplit: 0, hasHidden: false,
      rows: [{ tableDefId: 1, tableCode: 'T1', sheetCopyId: null, rowKey: 'r00001', columnCode: 'PERMIT', permitSource: 'row', permits: Permits, splitMonths: [] }],
    };
  },
};

for (const theme of ['light', 'dark'] as const) {
  test(`F394: a document whose months are submitted: headings and the cell with two permits (${theme})`, async ({ page }, info) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1366, height: 768 });
    const grid = await openDocument(page, fuel, 'en');
    await expect(grid.locator('revogr-header .ecr-header-month-status').nth(3)).toBeVisible({ timeout: 60_000 });
    const permits = grid.locator('.ecr-permit-history');
    await expect(permits).toBeVisible({ timeout: 60_000 });
    await page.evaluate((scheme) => document.documentElement.setAttribute('data-mantine-color-scheme', scheme), theme);
    const problems: string[] = [];
    for (const sorted of [false, true]) {
      if (sorted) {
        await grid.locator('revogr-header .rgHeaderCell', { hasText: 'January' }).locator('.ecr-header-unit').click();
        await expect(page.locator('[data-table-query-bar]')).toBeVisible();
      }
      for (const size of Sizes) {
        await page.evaluate((value) => {
          if (value === null) document.documentElement.removeAttribute('data-ecr-text-size');
          else document.documentElement.setAttribute('data-ecr-text-size', value);
        }, size ?? null);
        for (const width of [1366, 1600, 1900]) {
          await page.setViewportSize({ width, height: 900 });
          await page.waitForTimeout(400);
          const where = `${size ?? 'normal'}${sorted ? ', sorted' : ''}, ${String(width)}`;
          const heads = await page.evaluate(measureHeads);
          expect(heads.count, where).toBeGreaterThan(5);
          problems.push(...heads.problems.map((problem) => `${where}: ${problem}`));
          problems.push(...(await grid.evaluate((element) => {
            const found: string[] = [];
            for (const part of Array.from(element.querySelectorAll('revogr-viewport-scroll'))) {
              const head = part.querySelector('revogr-header')?.getBoundingClientRect();
              const first = part.querySelector('revogr-data[type="rgRow"] .rgRow')?.getBoundingClientRect();
              if (head !== undefined && first !== undefined && first.height > 0 && first.top < head.bottom - 0.6) found.push(`the first row begins at ${first.top.toFixed(1)}, the head ends at ${head.bottom.toFixed(1)}`);
            }

            return found;
          })).map((problem) => `${where}: ${problem}`));
          problems.push(...(await permits.evaluate((history) => {
            const cell = history.closest('.rgCell') as HTMLElement;
            const box = cell.getBoundingClientRect();
            const lock = getComputedStyle(cell, '::after');
            const end = box.right - (lock.content === 'none' ? 0 : parseFloat(lock.right) + parseFloat(lock.width));
            const found: string[] = lock.content === 'none' ? ['the cell has no lock: the case is not measured'] : [];
            for (const line of Array.from(history.querySelectorAll<HTMLElement>('.ecr-permit-history-line'))) {
              const range = document.createRange();
              range.selectNodeContents(line);
              const text = range.getBoundingClientRect();
              const own = line.getBoundingClientRect();
              if (Math.max(own.right, text.right) > end + 0.5) found.push(`"${line.textContent ?? ''}" ends at ${Math.max(own.right, text.right).toFixed(1)}, the lock begins at ${end.toFixed(1)}`);
              if (own.top < box.top - 0.6 || own.bottom > box.bottom + 0.6) found.push(`"${line.textContent ?? ''}" ${own.top.toFixed(1)}-${own.bottom.toFixed(1)} is not in its row ${box.top.toFixed(1)}-${box.bottom.toFixed(1)}`);
              const date = line.querySelector<HTMLElement>('.ecr-permit-history-date');
              if (date !== null && date.getBoundingClientRect().right > own.right + 0.5) found.push(`the date of "${line.textContent ?? ''}" is cut`);
            }

            return found;
          })).map((problem) => `${where}: ${problem}`));
          await page.screenshot({ path: info.outputPath(`f394-${theme}-${where.replace(/\W+/g, '-')}.png`) });
        }
      }
    }
    expect(problems, `${String(problems.length)}\n${problems.slice(0, 60).join('\n')}`).toEqual([]);
  });
}
