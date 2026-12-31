import { mkdirSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { seedTexts, serveWorld, type Language } from './gridWorld';

/**
 * Дошка документів: картка з 19+ аркушами не виходить за межі колонки, а сегменти смужки
 * мають заливку за станом (дефект людини 21.10: ряд порожніх пунктирних квадратів і підпис
 * «0 of 19 approved» за правою межею картки).
 *
 * ⚠ Відповідь переліку підміняється в браузері (19 аркушів у кожному документі): стенд
 * має один-два аркуші, а дефект проявляється лише на широкій смужці. Верстку міряє справжній Chromium.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';
const Sheets = 19;

test.describe('Дошка документів: картка з багатьма аркушами', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  // `ECR_E2E_REPEAT=5` — повтор N/5 для опису коміту (e2e-stand.ps1 не має `--repeat-each`).
  const repeats = Math.max(1, Number(process.env['ECR_E2E_REPEAT'] ?? '1') || 1);
  const runs = Array.from({ length: repeats }, (_, i) => i + 1).flatMap((run) => [1440, 500].map((width) => ({ run, width })));

  for (const { run, width } of runs) {
    test(`ширина ${String(width)}: підпис і сегменти в межах картки, сегменти залиті${repeats > 1 ? ` (прогін ${String(run)})` : ''}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await padSheets(page);
      await signIn(page, Operator.user, Operator.password);
      await page.goto(`/?periodKey=${PeriodKey}&view=board`);

      const bar = page.locator('[data-board-card] [data-segment-bar]').first();
      await expect(bar, 'на дошці немає смужки аркушів').toBeVisible({ timeout: 30_000 });
      await expect(bar.locator('[data-segment]')).toHaveCount(Sheets);

      const card = bar.locator('xpath=ancestor::*[@data-board-card][1]');
      if (ReportDir !== '') {
        mkdirSync(ReportDir, { recursive: true });
        await card.screenshot({ path: `${ReportDir}\\${process.env['ECR_E2E_SHOT_TAG'] ?? 'shot'}-${String(width)}.png` });
      }

      const cardBox = await card.boundingBox();
      expect(cardBox, 'картку не виміряно').not.toBeNull();
      const inside = (box: { x: number; y: number; width: number; height: number } | null, what: string): void => {
        expect(box, `${what}: не виміряно`).not.toBeNull();
        if (box === null || cardBox === null) return;
        expect(box.x, `${what}: виходить за ліву межу картки`).toBeGreaterThanOrEqual(cardBox.x - 1);
        expect(box.x + box.width, `${what}: виходить за праву межу картки`).toBeLessThanOrEqual(cardBox.x + cardBox.width + 1);
      };

      inside(await bar.locator('[data-segment-summary]').boundingBox(), 'підпис «N of M approved»');
      for (const seg of await bar.locator('[data-segment]').all()) {
        inside(await seg.boundingBox(), 'сегмент');
      }

      // Сегменти непорожні: фон непрозорий, а межа не пунктирна.
      const looks = await bar.locator('[data-segment]').evaluateAll((nodes) =>
        nodes.map((node) => {
          const style = getComputedStyle(node);
          return { background: style.backgroundColor, borderStyle: style.borderTopStyle };
        }),
      );
      for (const look of looks) {
        expect(look.background, 'сегмент без заливки').not.toMatch(/^rgba\(.*,\s*0\)$|^transparent$/);
        expect(look.borderStyle, 'сегмент з пунктирною рамкою').not.toBe('dashed');
      }
    });
  }
});

/** Кожному документу переліку — 19 аркушів: у першого всі Draft, у решти — суміш станів. */
async function padSheets(page: Page): Promise<void> {
  await page.route(/\/api\/v1\/documents\?/, async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as { items?: Array<Record<string, unknown>> };
    const states = ['Approved', 'Submitted', 'Rejected', 'Draft'];
    (body.items ?? []).forEach((item, index) => {
      const sheetStates: Record<string, string> = {};
      for (let n = 0; n < Sheets; n += 1) {
        sheetStates[`S${String(n + 1).padStart(2, '0')}`] = index === 0 ? 'Draft' : (states[n % states.length] ?? 'Draft');
      }
      item['sheetStates'] = sheetStates;
      delete item['sheets'];
    });
    await route.fulfill({ response, json: body });
  });
}

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/*
 * F385: the marks of a card ran out of its right edge ("Methodology results are out of date (2) needs a new check").
 * The page is real, its answers are made up here (`gridWorld.ts`), the texts are the seeds of the product; no stand is needed.
 */
const Year = 2026;
const at = '2026-10-05T11:42:00Z';
const everyMark = { hasLateEdits: true, sourceChangedPeriods: [202601], resultsStale: true, resultsStaleSince: at, resultsStaleUndetermined: 'PartiallyHidden', issuesAtLeast: true, errorCount: 2, warningCount: 0 };
const manyMarks = { ...everyMark, sourceChangedPeriods: null };

function madeUp(id: number, months: readonly string[], over: Record<string, unknown>): Record<string, unknown> {
  return {
    id, businessKey: `DOC-${String(id).padStart(6, '0')}`, nameL10n: { values: { en: `Facility ${String(id)}` } }, createdAt: at, projectId: 1, sheetCount: 1, sheetStates: {},
    periodKind: 'Monthly', periodStates: months.map((state, i) => ({ periodKey: Year * 100 + i + 1, state })), modifiedAt: at, modifiedByDisplayName: 'Aigerim Sadykova', ownerDisplayName: 'Aigerim Sadykova',
    errorCount: 0, warningCount: 0, hasLateEdits: false, ...over,
  };
}

/** A document in every column; `more` adds the sixth column, of the documents without approval. */
function madeUpDocuments(more: boolean): Record<string, unknown>[] {
  return [
    madeUp(1, ['Draft'], everyMark),
    madeUp(2, ['Draft'], { ...manyMarks, resultsStaleUndetermined: null, hasLateEdits: false }),
    madeUp(3, ['Draft'], { errorCount: 1 }),
    madeUp(4, ['Submitted'], manyMarks),
    madeUp(5, ['Rejected'], { ...everyMark, modifiedByDisplayName: 'Bekzhan-Alimkhan Nurmukhambetov-Zhaksylykov' }),
    madeUp(6, ['Approved'], { ...everyMark, errorCount: null, warningCount: null }),
    madeUp(7, ['Submitted', 'Draft'], everyMark),
    ...(more ? [madeUp(8, ['NoApproval'], everyMark)] : []),
  ];
}

async function openDocuments(page: Page, language: Language, view: 'board' | 'table', documents: readonly unknown[], texts: Record<string, string> = {}, more: (at: string) => unknown = () => undefined): Promise<void> {
  const calendar = { projectId: 1, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC', policy: {}, periods: [1, 2].map((month) => ({ id: month, periodKey: Year * 100 + month, state: 'Open', isCurrent: month === 1, year: Year, sequence: month, startsAt: at, endsAt: at, periodEnd: '2026-12-31', graceEndsAt: null, reopenedUntil: null })) };
  await serveWorld(page, { columns: [], rows: [] }, language, (path) => {
    const own = more(path);
    if (own !== undefined) return own;
    if (path.startsWith('/ui-strings/')) return { language, revision: 1, strings: { ...seedTexts(language), ...texts } };
    if (path === '/me') return { userId: 1, userName: 'stand', displayName: 'Stand User', language, permissions: ['Document.View', 'Project.View'], denies: [], grants: { 'Project:1': 'Manage' }, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
    if (path === '/projects') return { items: [{ id: 1, code: 'PRJ', nameL10n: { values: { en: 'Project' } }, status: 'Active' }], nextCursor: null, totalCount: 1 };
    if (path === '/projects/1/periods') return calendar;
    if (path === '/documents/years') return [Year];
    if (path === '/documents/summary') return { draft: 3, partlySubmitted: 1, submitted: 1, approved: 1, rejected: 1, withIssues: 5 };
    if (path === '/documents') return { items: documents, nextCursor: null, totalCount: documents.length };

    return undefined;
  });
  await page.goto(`/?year=${String(Year)}&view=${view}`);
}

/** Every mark and every piece of its text against the box it belongs to; what is found wrong, in words. */
async function marksOutside(page: Page, box: string): Promise<string[]> {
  return page.locator(box).evaluateAll((boxes) => boxes.flatMap((node) => {
    const style = getComputedStyle(node);
    const edge = node.getBoundingClientRect().right - parseFloat(style.paddingRight) - parseFloat(style.borderRightWidth);
    const start = node.getBoundingClientRect().left + parseFloat(style.paddingLeft);
    const marks = [...node.querySelectorAll('[data-late-edits],[data-source-changed],[data-results-stale],[data-results-stale-undetermined],[data-issue-count],[data-issues-inexact],[data-issues-unknown],[data-issues-label],[data-status-kind]')];
    const boxesOf = marks.map((mark) => mark.getBoundingClientRect());

    return marks.flatMap((mark, i) => {
      const range = document.createRange();
      range.selectNodeContents(mark);
      const [own, text] = [boxesOf[i] as DOMRect, range.getBoundingClientRect()];
      const what = `${node.getAttribute('data-board-card') ?? node.getAttribute('data-column') ?? ''}: ${mark.textContent}`;
      const cut = [mark, ...mark.querySelectorAll('*')].some((part) => part instanceof HTMLElement && getComputedStyle(part).overflowX === 'hidden' && (part.scrollWidth > part.clientWidth + 1 || part.scrollHeight > part.clientHeight + 2));
      const over = boxesOf.some((other, j) => j > i && Math.min(own.right, other.right) - Math.max(own.left, other.left) > 1 && Math.min(own.bottom, other.bottom) - Math.max(own.top, other.top) > 1);

      return [
        ...(own.right > edge + 1 || text.right > edge + 1 ? [`${what} is ${String(Math.round(Math.max(own.right, text.right) - edge))} px past the edge`] : []),
        ...(own.left < start - 1 ? [`${what} begins outside`] : []),
        ...(cut ? [`${what} is cut`] : []),
        ...(over ? [`${what} lies over another mark`] : []),
      ];
    });
  }));
}

/** The person and the date beside the marks: cut only when the whole line of the card is too short for them. */
async function namesSqueezed(page: Page): Promise<string[]> {
  return page.locator('[data-board-card]').evaluateAll((cards) => cards.flatMap((card) => {
    const who = card.querySelector('.ecr-board-who') as HTMLElement;
    const style = getComputedStyle(card);
    const line = card.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);

    return who.scrollWidth > who.clientWidth + 1 && who.clientWidth < line - 1 ? [`${card.getAttribute('data-board-card') ?? ''}: ${String(who.clientWidth)} of ${String(who.scrollWidth)} px`] : [];
  }));
}

test.describe('documentsBoardCard F385: the marks stay in the card', () => {
  test.describe.configure({ timeout: 120_000 });

  for (const language of ['en', 'ru', 'kz'] as const) {
    for (const more of [false, true]) {
      test(`${language}, ${more ? 'six' : 'five'} columns: every mark is inside the card and whole, the person is readable`, async ({ page }, info) => {
        await openDocuments(page, language, 'board', madeUpDocuments(more));
        await expect(page.locator('[data-board-card]')).toHaveCount(more ? 8 : 7, { timeout: 60_000 });
        await expect(page.locator('[data-board-column]')).toHaveCount(more ? 6 : 5);
        // 700 px: the columns are at their least width (200 px) and the board scrolls.
        for (const width of [1600, 1366, 700]) {
          await page.setViewportSize({ width, height: 900 });
          await page.waitForTimeout(300);
          await page.screenshot({ path: info.outputPath(`board-${language}-${more ? '6' : '5'}-${String(width)}.png`), fullPage: true });
          expect.soft(await marksOutside(page, '[data-board-card]'), `${String(width)} px: marks`).toEqual([]);
          expect.soft(await namesSqueezed(page), `${String(width)} px: the person`).toEqual([]);
          if (width === 1366 && !more) {
            const broken = await page.locator('[data-issues-inexact]').evaluateAll((words) => words.filter((word) => {
              const [own, number] = [word.getBoundingClientRect(), word.parentElement?.querySelector('[data-issue-count]')?.getBoundingClientRect()];

              return number === undefined || own.top > number.bottom || own.height > 1.7 * parseFloat(getComputedStyle(word).lineHeight);
            }).map((word) => word.textContent));
            expect.soft(broken, '1366 px: the issues are one line').toEqual([]);
          }
        }
      });
    }
  }

  test('a mark longer than the card breaks its text, words and one endless word alike', async ({ page }, info) => {
    await page.setViewportSize({ width: 1366, height: 900 });
    await openDocuments(page, 'en', 'board', madeUpDocuments(true), {
      'documents.lateEdits': 'A mark of many ordinary words that is far longer than one line of a card',
      'documents.methodologyResultsStale': 'Donaudampfschifffahrtselektrizitaetenhauptbetriebswerkbauunterbeamtengesellschaft',
      'documents.issuesNeedCheck': 'Rindfleischetikettierungsueberwachungsaufgabenuebertragungsgesetz',
    });
    await expect(page.locator('[data-board-card]')).toHaveCount(8, { timeout: 60_000 });
    await page.screenshot({ path: info.outputPath('board-long.png'), fullPage: true });
    expect(await marksOutside(page, '[data-board-card]')).toEqual([]);
  });

  test('a card has no line that says nothing, and the number reads with its words', async ({ page }) => {
    await openDocuments(page, 'en', 'board', madeUpDocuments(false));
    const card = page.locator('[data-board-card="DOC-000002"]');
    await expect(card).toBeVisible({ timeout: 60_000 });
    // The documents of a year have no strip of sheets: a dash in its place told nothing.
    await expect(card.getByText('—', { exact: true })).toHaveCount(0);
    await expect(card.locator('[data-issue-count]')).toHaveText('2');
    await expect(card.locator('[data-issues-inexact]')).toHaveText('new check needed');
    await expect(card.locator('[data-issues-label]')).toHaveText('Issues:');
    // An unknown number says why it is not there.
    await expect(page.locator('[data-board-card="DOC-000006"] [data-issues-unknown]')).toHaveText('Issues: number hidden');
  });

  test('the table of documents: every mark is inside its cell', async ({ page }, info) => {
    for (const language of ['en', 'ru', 'kz'] as const) {
      await openDocuments(page, language, 'table', madeUpDocuments(true));
      await expect(page.locator('[data-document-row]')).toHaveCount(8, { timeout: 60_000 });
      for (const width of [1600, 1366, 700]) {
        await page.setViewportSize({ width, height: 900 });
        await page.waitForTimeout(300);
        await page.screenshot({ path: info.outputPath(`table-${language}-${String(width)}.png`), fullPage: true });
        expect.soft(await marksOutside(page, '[data-document-row] > [data-column="updated"], [data-document-row] > [data-column="issues"]'), `${language} ${String(width)} px`).toEqual([]);
      }
    }
  });

  test('the cards of My tasks: nothing runs out of a card', async ({ page }, info) => {
    const key = 'FACILITY_WITH_A_VERY_LONG_CODE_OF_ITS_OWN-2026-000001';
    const assignment = (assignmentId: number, status: string, isOverdue: boolean): Record<string, unknown> => ({
      assignmentId, documentId: 1, documentKey: key, periodKey: 202601, slice: { sheetCode: 'S1', sheetNameL10n: { values: { en: 'Sheet' } } }, status, statusChangedAt: at, isOverdue, expiresAt: at, delegatedByDisplayName: 'Person', returnReason: null,
    });
    const job = (jobId: string, state: string): Record<string, unknown> => ({ jobId, jobCode: 'Ecr.Application.Ports.IExcelExportJob', state, percent: 40, startedAt: at, updatedAt: at, createdAt: at, projectCode: key, documentId: 1, documentKey: key, attempt: 1, maxAttempts: 3 });
    for (const language of ['en', 'ru', 'kz'] as const) {
      await openDocuments(page, language, 'board', [madeUp(1, ['Draft'], { ...everyMark, businessKey: key })], {}, (path) => {
        if (path === '/me/edit-assignments') return { assignedToMe: [assignment(1, 'Assigned', true), assignment(2, 'InProgress', false)], awaitingMyValidation: [assignment(3, 'Filled', false)], sentByMe: [] };
        if (path === '/me/returned-sheets' || path === '/me/approval-queue' || path === '/me/project-tasks') return { items: [], nextCursor: null, totalCount: 0 };
        if (path === '/jobs') return [job('IExcelExportJob~1', 'Running'), job('IExcelExportJob~2', 'Failed')];

        return undefined;
      });
      await page.getByRole('button', { name: seedTexts(language)['jobs.myTasks'] as string }).first().click();
      const drawer = page.getByRole('dialog');
      await expect(drawer.locator('[data-edit-assignment]')).toHaveCount(3, { timeout: 60_000 });
      await expect(drawer.locator('[data-stale-document]').first()).toBeVisible();
      for (const width of [1366, 420]) {
        await page.setViewportSize({ width, height: 900 });
        await page.waitForTimeout(400);
        await page.screenshot({ path: info.outputPath(`tasks-${language}-${String(width)}.png`) });
        const out = await drawer.locator('.mantine-Card-root').evaluateAll((cards) => cards.flatMap((card) => {
          const edge = card.getBoundingClientRect().right;

          return [...card.querySelectorAll('*')].filter((part) => part.getBoundingClientRect().right > edge + 1 || (part instanceof HTMLElement && getComputedStyle(part).overflowX === 'hidden' && part.scrollWidth > part.clientWidth + 1)).map((part) => `${part.tagName} ${(part.textContent ?? '').slice(0, 60)}`);
        }));
        expect.soft(out, `${language} ${String(width)} px`).toEqual([]);
        // A short word is not broken to make room for a long key.
        const broken = await drawer.locator('.mantine-Card-root a').evaluateAll((links) => links.filter((link) => /^\S+$/.test(link.textContent ?? '') && (link.textContent ?? '').length < 15 && link.getClientRects().length > 0 && link.getBoundingClientRect().height > 1.7 * parseFloat(getComputedStyle(link).lineHeight)).map((link) => link.textContent));
        expect.soft(broken, `${language} ${String(width)} px: words of links`).toEqual([]);
      }
    }
  });
});
