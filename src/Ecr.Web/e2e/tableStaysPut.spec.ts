import { mkdirSync } from 'node:fs';
import { expect, test, type Page, type Request, type Response } from '@playwright/test';
import { firstDataCell } from './gridCells';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, ok } from './missingInputsFixture';

/**
 * fx-table-moves-after-edit: after every edit the table moved by 18-32 px, because what stands above it changed its height, and the next click landed
 * on another cell or on a column header, where it added a sort. The rule: a cell is at the same place before, during and after a save and the
 * recalculation it starts. Every frame is measured, and the test says which part above the table changed. Real document, real server.
 */
/** The narrow ones as well: the page beside another window. */
const Widths = [900, 1024, 1180, 1366, 1600];
const Shots = 'test-results/table-stays-put';

interface Frame { readonly at: number; readonly top: number; readonly above: string }

/** Notes the place of the first cell on every frame, with the heights of everything above it, whenever something changes. */
async function watch(page: Page): Promise<void> {
  await page.evaluate(() => {
    const store = window as unknown as { __frames: Frame[]; __watching: boolean };
    interface Frame { at: number; top: number; above: string }
    store.__frames = [];
    const said: string[] = [];
    (window as unknown as { __said: string[] }).__said = said;
    store.__watching = true;
    const started = performance.now();
    const look = (): void => {
      if (!store.__watching) return;
      const cell = document.querySelector('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"]');
      const parts: string[] = [];
      let node: Element | null = document.querySelector('revo-grid');
      while (node !== null && node.tagName !== 'BODY' && node.parentElement !== null) {
        for (let one = node.previousElementSibling; one !== null; one = one.previousElementSibling) {
          const box = one.getBoundingClientRect();
          if (box.height > 0) parts.push(`${one.getAttribute('data-testid') ?? one.getAttribute('data-notice-shown') ?? (String(one.className).split(' ')[0] || one.tagName.toLowerCase())} ${String(Math.round(box.height * 10) / 10)}`);
        }
        node = node.parentElement;
      }
      const top = cell === null ? -1 : Math.round((cell.getBoundingClientRect().top + window.scrollY) * 10) / 10;
      const above = parts.join(', ');
      const words = document.querySelector<HTMLElement>('[data-testid="document-head"]')?.innerText.replace(/\s+/g, ' ') ?? '';
      if (said.at(-1) !== words) said.push(words);
      const last = store.__frames.at(-1);
      if (last === undefined || last.top !== top || last.above !== above) store.__frames.push({ at: Math.round(performance.now() - started), top, above });
      requestAnimationFrame(look);
    };
    look();
  });
}
const frames = (page: Page): Promise<Frame[]> =>
  page.evaluate(() => {
    const store = window as unknown as { __frames: Frame[]; __watching: boolean };
    interface Frame { at: number; top: number; above: string }
    store.__watching = false;

    return store.__frames;
  });

/** What a recalculation and its re-reads may take at most, and how long the table is watched after the last edit. */
const RecalculationMs = 9_000;

/**
 * Notes what the page asks from here on. The answer waits until the recalculation of the edit has ended (`…/settle` says so) and the page has
 * asked nothing for a second, at most as long as before: the watch goes on during the next edit, so what comes later is still measured.
 */
function followRecalculation(page: Page): () => Promise<void> {
  const open = new Set<Request>();
  let ended = false;
  let quietSince = Date.now();
  const began = (request: Request): void => {
    if (request.url().includes('/api/')) open.add(request);
  };
  const over = (request: Request): void => {
    if (open.delete(request)) quietSince = Date.now();
  };
  const answered = async (response: Response): Promise<void> => {
    if (!response.url().includes('/settle?')) return;
    const answer = (await response.json().catch(() => null)) as { job?: { state?: string }; calcStatus?: { activeJobs?: unknown[] } | null } | null;
    const state = answer?.job?.state;
    if (state !== undefined && state !== 'Queued' && state !== 'Running') ended = (answer?.calcStatus?.activeJobs ?? []).length === 0;
  };
  const onResponse = (response: Response): void => void answered(response);
  page.on('request', began);
  page.on('requestfinished', over);
  page.on('requestfailed', over);
  page.on('response', onResponse);

  return async () => {
    const until = Date.now() + RecalculationMs;
    while (Date.now() < until && !(ended && open.size === 0 && Date.now() - quietSince >= 1_000)) await page.waitForTimeout(100);
    page.off('request', began);
    page.off('requestfinished', over);
    page.off('requestfailed', over);
    page.off('response', onResponse);
  };
}

/** Only what differs between two states of the parts above the table. */
function changed(before: string, now: string): string {
  const [a, b] = [before.split(', '), now.split(', ')];

  return `gone: ${a.filter((one) => !b.includes(one)).join('; ') || '-'} | new: ${b.filter((one) => !a.includes(one)).join('; ') || '-'}`;
}

test('tableStaysPut: a cell is at the same place before, during and after a save and a recalculation - en/ru/kz, 1366/1600', async ({ page, browser }) => {
  test.setTimeout(900_000);
  mkdirSync(Shots, { recursive: true });
  await signIn(page);
  const created = await createEditor(page, browser);
  const moved: string[] = [];
  const quiet: string[] = [];
  try {
    const editor = await editorContext(browser, Editor.password);
    const doc = await arrange(page, editor.request).finally(() => editor.close());
    let value = 20;
    for (const language of ['en', 'ru', 'kz']) {
      await ok(await page.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(language) }), language);
      for (const width of Widths) {
        const where = `${language} ${String(width)}`;
        await page.setViewportSize({ width, height: 900 });
        await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
        const target = page.locator('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"][data-rgcol="0"]').first(); // the input of the methodology
        await expect(firstDataCell(page.locator('revo-grid').first())).toBeVisible({ timeout: 60_000 });
        await page.waitForTimeout(3_000); // the page has come to rest
        await page.screenshot({ path: `${Shots}/${language}-${String(width)}-1-before.png` });
        await watch(page);
        for (let edit = 0; edit < 2; edit += 1) {
          value += 1;
          const recalculated = edit === 0 ? followRecalculation(page) : null;
          const saved = page.waitForResponse((answer) => answer.request().method() === 'PATCH' && answer.url().endsWith('/cells'), { timeout: 20_000 });
          await target.click();
          await page.keyboard.type(String(value));
          await page.keyboard.press('Enter');
          await saved;
          if (edit === 0) await page.screenshot({ path: `${Shots}/${language}-${String(width)}-2-saved.png` });
          if (recalculated !== null) await recalculated();
          else await page.waitForTimeout(RecalculationMs); // the whole time after the last edit: whatever comes late, of both edits
        }
        await page.screenshot({ path: `${Shots}/${language}-${String(width)}-3-after.png` });
        const all = await frames(page);
        const said = await page.evaluate(() => (window as unknown as { __said: string[] }).__said);
        const first = all[0];
        if (first === undefined) throw new Error('nothing was measured');
        for (const [i, one] of all.entries()) {
          const before = all[i - 1];
          if (before !== undefined && one.top !== before.top) moved.push(`${where}, ${String(one.at)} ms: ${String(before.top)} -> ${String(one.top)}; ${changed(before.above, one.above)}`);
        }
        console.log(`[tableStaysPut] ${where}: first ${String(first.top)}, ${String(all.length)} states; above: ${first.above}`);
        console.log(`[tableStaysPut] ${where} said: ${said.join(' || ')}`);
        if (said.length < 2 && language === 'en') quiet.push(where);
      }
    }
  } finally {
    await page.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify('en') });
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
  for (const one of moved) console.log(`[tableStaysPut] MOVED ${one}`);
  expect(moved, moved.join('\n')).toEqual([]);
  expect(quiet, 'the head said nothing about the edit there: nothing was proven').toEqual([]);
});
