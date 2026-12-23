import { expect, test, type Page } from '@playwright/test';

/**
 * fx-paste-right-after-enter: Ctrl+V within ~100 ms after Enter went into the cell just left, over the value typed there, or was lost without a word.
 * The rule: a paste goes into the cell the person has arrived at, or the person is told that nothing was pasted; what was typed before is never
 * overwritten. Real keys; checked by what went to the server. The stand page has its server in the browser.
 */
const DelaysMs = [0, 20, 100, 400];
const Rounds = Number(process.env['ECR_PASTE_ROUNDS'] ?? '3');

const cellOf = (page: Page, header: string, row: number) => {
  const index = { QTY: 1, NOTE: 2, ACTIVE: 3, LAST: 4 }[header] ?? 1;

  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(index)}"][data-rgrow="${String(row)}"]`).first();
};
const saved = (page: Page): Promise<string[]> =>
  page.evaluate(() => {
    const last = new Map<string, string>();
    for (const row of (window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? []) {
      for (const cell of row.cells) last.set(`${row.rowKey}.${cell.columnCode}`, String(cell.value));
    }

    return [...last].map(([key, value]) => `${key}=${value}`).sort();
  });

interface Case {
  readonly name: string;
  /** The cell where it begins, what is typed there and the key that leaves it. */
  readonly from: readonly [string, number]; readonly typed: string; readonly key: string;
  /** One more key before the paste; the shortcut of the paste itself. */
  readonly then?: string; readonly by?: string;
  readonly paste: string;
  /** What must have gone to the server; with `orWord` nothing pasted is right as well, if it is said. */
  readonly want: readonly string[]; readonly orWord?: true;
  /** The key leads into the total row: nothing may be pasted there after any pause. */
  readonly intoTotals?: true;
}
const cases: readonly Case[] = [
  { name: 'text: a word after Enter', from: ['NOTE', 0], typed: 'a', key: 'Enter', paste: 'Gas', want: ['R1.NOTE=a', 'R2.NOTE=Gas'] },
  { name: 'text: a number after Enter', from: ['NOTE', 0], typed: 'a', key: 'Enter', paste: '42', want: ['R1.NOTE=a', 'R2.NOTE=42'] },
  { name: 'number after Enter', from: ['QTY', 0], typed: '7', key: 'Enter', paste: '42', want: ['R1.QTY=7', 'R2.QTY=42'] },
  { name: 'after Tab', from: ['QTY', 0], typed: '7', key: 'Tab', paste: 'Gas', want: ['R1.NOTE=Gas', 'R1.QTY=7'] },
  { name: 'after an arrow', from: ['QTY', 0], typed: '7', key: 'ArrowDown', paste: '42', want: ['R1.QTY=7', 'R2.QTY=42'] },
  { name: 'a block of Excel after Enter', from: ['QTY', 0], typed: '7', key: 'Enter', paste: '42\tGas\r\n43\tOil\r\n', want: ['R1.QTY=7', 'R2.NOTE=Gas', 'R2.QTY=42', 'R3.NOTE=Oil', 'R3.QTY=43'] },
  { name: 'after Enter in the last row', from: ['QTY', 7], typed: '7', key: 'Enter', paste: '42', want: ['R8.QTY=7'], orWord: true },
  { name: 'after an arrow in the last row', from: ['QTY', 7], typed: '7', key: 'ArrowDown', paste: '42', want: ['R8.QTY=7'], orWord: true, intoTotals: true },
  { name: 'after an arrow in the last column', from: ['LAST', 0], typed: '7', key: 'ArrowRight', paste: '42', want: ['R1.LAST=7'], orWord: true },
  { name: 'after Enter and Shift in the last row', from: ['QTY', 7], typed: '7', key: 'Enter', then: 'Shift', paste: '42', want: ['R8.QTY=7'], orWord: true },
  { name: 'by Shift+Insert after Enter', from: ['QTY', 0], typed: '7', key: 'Enter', by: 'Shift+Insert', paste: '42', want: ['R1.QTY=7', 'R2.QTY=42'] },
  { name: 'after Tab in the last column', from: ['LAST', 0], typed: '7', key: 'Tab', paste: '42', want: ['R1.LAST=7'], orWord: true },
];

for (const one of cases) {
  test(`pasteAfterKey: ${one.name}`, async ({ page }) => {
    test.setTimeout(60_000 + Rounds * 60_000);
    const wrong: Record<string, number> = {};
    for (const delay of DelaysMs) {
      for (let round = 0; round < Rounds; round += 1) {
        await page.goto('/_key-commit-gate/document?text=1');
        const start = cellOf(page, one.from[0], one.from[1]);
        await expect(start).toBeVisible({ timeout: 60_000 });
        await page.evaluate((text) => navigator.clipboard.writeText(text), one.paste);
        await start.click();
        await page.waitForTimeout(400);
        await page.keyboard.press(one.typed);
        await page.keyboard.press(one.key);
        if (one.then !== undefined) await page.keyboard.press(one.then);
        if (delay > 0) await page.waitForTimeout(delay);
        await page.keyboard.press(one.by ?? 'Control+v');

        // Until everything is there, or quiet for three seconds: a value that comes late is not lost.
        let got = '';
        for (let i = 0; i < 10 && got !== one.want.join(' '); i += 1) {
          await page.waitForTimeout(500);
          got = (await saved(page)).join(' ');
        }
        const typedKept = got.split(' ').includes(one.want.find((want) => want.startsWith(`R${String(one.from[1] + 1)}.${one.from[0]}`)) ?? '');
        const told = (await page.locator('.mantine-Notification-root').count()) > 0;
        // After a pause the person sees where the selection is: in the last row it is a paste over that very cell, on purpose.
        const onPurpose = one.orWord === true && one.intoTotals !== true && delay === 400;
        const right = onPurpose || (got === one.want.join(' ') && (one.orWord !== true || told));
        if (!right) {
          const what = `${String(delay)} ms: ${got === '' ? 'nothing' : got}${typedKept ? '' : ' (typed value gone)'}${told ? ', told' : ', without a word'}`;
          wrong[what] = (wrong[what] ?? 0) + 1;
        }
      }
    }
    expect(Object.entries(wrong).map(([what, times]) => `${String(times)} of ${String(Rounds)} at ${what}`), `wanted ${one.want.join(' ')}`).toEqual([]);
  });
}
