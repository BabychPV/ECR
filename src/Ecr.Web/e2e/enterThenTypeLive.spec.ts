import { expect, test, type Page } from '@playwright/test';

/**
 * fx-enter-type-lost: click, Enter, a number, Enter at the pace of a quick person and of a slow one. Found by a tester on the stand: the first Enter
 * did not open the field, and the number typed after it was gone. The rule: what was typed is in the cell that was clicked, or in its open field.
 * Real keys on the stand page, whose server is in the browser; checked by what went to that server.
 */
const Stand = '/_key-commit-gate/document';
const PausesMs = [0, 50, 150, 400];
const Rounds = Number(process.env['ECR_ENTER_ROUNDS'] ?? '20');

interface Kind {
  readonly name: string;
  readonly query: string;
  /** Rows used on one page before it is loaded again; 1 - every round meets a table that is still drawing. */
  readonly rows: number;
  /** Before each round: nothing, a save just made in another row, or a recalculation whose refresh arrives during the round. */
  readonly before?: 'save' | 'refresh';
  readonly settle: number;
  readonly slower?: number;
  readonly hidden?: true;
}
const kinds: readonly Kind[] = [
  { name: 'a small table', query: '', rows: 6, settle: 500 },
  { name: 'a large table that is still drawing', query: '?big=500x60', rows: 1, settle: 0 },
  { name: 'right after a save in another row', query: '', rows: 3, before: 'save', settle: 500 },
  { name: 'while the refresh after a recalculation arrives', query: '?calc=1', rows: 3, before: 'refresh', settle: 500 },
  { name: 'on a machine four times slower', query: '?big=200x20', rows: 6, settle: 500, slower: 4 },
  { name: 'in a page that is not on the screen (one frame a second)', query: '', rows: 6, settle: 500, hidden: true },
];

/** QTY by its place in the whole table: the first columns of a wide one are pinned and counted in a section of their own. */
const cell = (page: Page, row: number) => page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="2"][data-rgrow="${String(row)}"]`).first();
const field = (page: Page) => page.locator('.edit-input-wrapper input');
const sentFor = (page: Page, rowKey: string): Promise<string> =>
  page.evaluate(
    (key) =>
      ((window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? [])
        .filter((row) => row.rowKey === key)
        .flatMap((row) => row.cells.filter((one) => one.columnCode === 'QTY').map((one) => String(one.value)))
        .join(','),
    rowKey,
  );

async function click(page: Page, row: number): Promise<void> {
  const box = await cell(page, row).boundingBox();
  if (box === null) throw new Error(`row ${String(row)} is not on the screen`);
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
}

for (const kind of kinds) {
  test(`enterThenType: ${kind.name}`, async ({ page }) => {
    test.setTimeout(1_500_000);
    if (kind.hidden === true) {
      await page.addInitScript(() => {
        window.requestAnimationFrame = (run) => window.setTimeout(() => run(performance.now()), 1_000);
        Object.defineProperty(document, 'visibilityState', { get: () => 'hidden' });
        Object.defineProperty(document, 'hidden', { get: () => true });
      });
    }
    const seen: Record<string, number> = {};
    const lost: string[] = [];
    let used = kind.rows;
    for (const pause of PausesMs) {
      for (let round = 0; round < (kind.hidden === true ? Math.ceil(Rounds / 2) : Rounds); round += 1) {
        if (used >= kind.rows) {
          await page.goto(`${Stand}${kind.query}`);
          await expect(cell(page, 1)).toBeVisible({ timeout: 60_000 });
          if (kind.slower !== undefined) await (await page.context().newCDPSession(page)).send('Emulation.setCPUThrottlingRate', { rate: kind.slower });
          if (kind.settle > 0) await page.waitForTimeout(kind.settle);
          used = 0;
        }
        const row = kind.before === undefined ? used + 1 : used * 2 + 2;
        used += 1;
        if (kind.before !== undefined) {
          await click(page, row - 1);
          await page.keyboard.press('7');
          await page.keyboard.press('Enter');
          // The stand finishes the recalculation 1.5 s after the save.
          if (kind.before === 'refresh') await page.waitForTimeout(1_250 + (round % 5) * 80);
        }
        await click(page, row);
        if (pause > 0) await page.waitForTimeout(pause);
        await page.keyboard.press('Enter');
        if (pause > 0) await page.waitForTimeout(pause);
        const opened = pause >= 150 ? (await field(page).count()) > 0 : null;
        await page.keyboard.press('2');
        await page.keyboard.press('0');
        if (pause > 0) await page.waitForTimeout(pause);
        await page.keyboard.press('Enter');

        let result = '';
        for (let i = 0; i < 16 && result === ''; i += 1) {
          await page.waitForTimeout(250);
          if ((await sentFor(page, `R${String(row + 1)}`)).endsWith('20')) result = 'saved';
          else if (i >= 8 && (await field(page).count()) > 0 && (await field(page).first().inputValue().catch(() => '')).endsWith('20')) result = 'in the open field';
        }
        const others = await page.evaluate(() => JSON.stringify((window as unknown as { __standPatches?: unknown[] }).__standPatches ?? []).slice(-160));
        const told = (await page.locator('.mantine-Notification-root').count()) > 0;
        if (result === '') {
          result = `LOST${told ? ', told' : ', without a word'}`;
          lost.push(`${String(pause)} ms, row ${String(row + 1)}: ${result}; opened ${String(opened)}; last ${others}`);
          used = kind.rows; // a clean page after a loss
        }
        const key = `${String(pause)} ms: ${result}${opened === false ? ' (the first Enter had not opened the field yet)' : ''}`;
        seen[key] = (seen[key] ?? 0) + 1;
      }
    }
    console.log(`[enterThenType] ${kind.name}: ${JSON.stringify(seen)}`);
    expect(lost, lost.join('\n')).toEqual([]);
  });
}
