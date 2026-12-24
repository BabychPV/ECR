import { expect, test } from '@playwright/test';
import { cellOf, clipboardText, openWorld, type World } from './gridWorld';

/**
 * A tester's finding: a copy of a list column put the internal number of the entry on the clipboard. The real grid and the clipboard of the
 * browser, on two made-up tables: equipment (flat) and permits (rows with names). A list column copies what it shows; the same clipboard is
 * pasted back.
 */
const equipment: World = {
  columns: [
    { code: 'NOTE', header: 'Note', dataType: 'String' },
    { code: 'KIND', header: 'Type of equipment', dataType: 'Lookup', lookupRegistryDefId: 42 },
    { code: 'SPARE', header: 'Spare equipment', dataType: 'Lookup', lookupRegistryDefId: 42 },
    { code: 'QTY', header: 'Quantity', dataType: 'Decimal', scale: 2 },
  ],
  rows: [
    { cells: { NOTE: 'first', KIND: 701, QTY: '5.0000000000' } },
    { cells: { NOTE: 'second', KIND: 703, QTY: '7.5000000000' } },
    { cells: { NOTE: 'third', KIND: 702, QTY: '1' } },
  ],
  registries: { KINDS: { id: 42, entries: [{ id: 701, code: 'P-1', display: 'Pump, small' }, { id: 702, code: 'F-1', display: 'Fan' }, { id: 703, code: 'F-2', display: 'Fan' }] } },
};

const permits: World = {
  columns: [
    { code: 'SITE', header: 'Site', dataType: 'Lookup', lookupRegistryDefId: 7 },
    { code: 'PERMIT', header: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 8 },
  ],
  rows: [
    { label: 'Boiler house', cells: { SITE: 12, PERMIT: 31 } },
    { label: 'Workshop', cells: { SITE: 13, PERMIT: 32 } },
    { label: 'Store', cells: {} },
    { label: 'Yard', cells: {} },
  ],
  registries: {
    SITES: { id: 7, entries: [{ id: 12, code: 'S1', display: 'West' }, { id: 13, code: 'S2', display: 'East' }] },
    PERMITS: { id: 8, entries: [{ id: 31, code: '0014', display: '0014', typeCode: 'AIR', typeName: 'Air' }, { id: 32, code: '0014', display: '0014', typeCode: 'WTR', typeName: 'Water' }] },
  },
};

test.setTimeout(180_000);

test('equipment: a block is copied as shown, pasted into another column of the list, and a cut gives the same', async ({ page }) => {
  const { sent, grid } = await openWorld(page, equipment);
  await expect(cellOf(grid, 1, 0)).toHaveText('Pump, small');
  await cellOf(grid, 1, 0).click();
  await cellOf(grid, 1, 2).click({ modifiers: ['Shift'] });
  await page.keyboard.press('Control+c');
  await expect.poll(() => clipboardText(page)).toBe('Pump, small\nFan\nFan\n');

  // The two fans are two entries: the clipboard of our own table knows which is which.
  await cellOf(grid, 2, 0).click();
  await page.keyboard.press('Control+v');
  await expect.poll(() => sent).toEqual([['r00001', 'SPARE', 701], ['r00002', 'SPARE', 703], ['r00003', 'SPARE', 702]]);

  sent.length = 0;
  await cellOf(grid, 1, 1).click();
  await cellOf(grid, 3, 1).click({ modifiers: ['Shift'] });
  await page.keyboard.press('Control+x');
  await expect.poll(() => clipboardText(page)).toBe('Fan\tFan\t7.5\n');
  await expect(cellOf(grid, 1, 1)).toHaveText('');
});

test('permits: the shown text with the type, back into the table with row names', async ({ page }) => {
  const { sent, grid } = await openWorld(page, permits);
  await expect(cellOf(grid, 2, 1)).toHaveText('0014 — Water');
  await cellOf(grid, 1, 0).click();
  await cellOf(grid, 2, 1).click({ modifiers: ['Shift'] });
  await page.keyboard.press('Control+c');
  await expect.poll(() => clipboardText(page)).toBe('West\t0014 — Air\nEast\t0014 — Water\n');
  await cellOf(grid, 1, 2).click();
  await page.keyboard.press('Control+v');
  await expect.poll(() => sent).toEqual([['r00003', 'SITE', 12], ['r00003', 'PERMIT', 31], ['r00004', 'SITE', 13], ['r00004', 'PERMIT', 32]]);
});

test('two entries with the same name from another program: nothing is pasted, the window says why and what to do', async ({ page }, info) => {
  const { sent, grid } = await openWorld(page, equipment);
  await expect(cellOf(grid, 1, 0)).toHaveText('Pump, small');
  await page.evaluate(() => navigator.clipboard.writeText('Pump, small\nFan\n'));
  await cellOf(grid, 1, 0).click();
  await page.keyboard.press('Control+v');
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('F-1');
  await expect(dialog).toContainText('F-2');
  expect(sent).toEqual([]);
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 700 });
    await page.screenshot({ path: info.outputPath(`1-refusal-${String(width)}.png`) });
  }
});
