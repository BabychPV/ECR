import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * C09: the number of a table in a tree is whole, stands at least 6 px before the name, and the names of one list begin on one line.
 * ⛔ The number had a fixed width of 30 px: "10.5" ran into its name, from "10.10" on the name covered the last digit.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';
const MinGap = 6;

/** Tables of a sheet by its place; the others have one. */
const TablesOf: Readonly<Record<number, number>> = { 10: 15, 12: 100 };
const Sheets = 12;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);
  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function arrange(page: Page): Promise<string> {
  const stamp = String(Date.now());
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2ETreeNo${stamp}`, nameL10n: { en: `E2E tree numbers ${stamp}` } } }),
    'template',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'version',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  for (let s = 1; s <= Sheets; s += 1) {
    await ok(
      await page.request.put(`${base}/sheets/S${String(s)}`, {
        data: { nameL10n: { en: `Sheet ${String(s)}` }, ordinal: s, isMandatory: true, isVisible: true, sheetGroup: null },
      }),
      `sheet ${String(s)}`,
    );
    for (let n = 1; n <= (TablesOf[s] ?? 1); n += 1) {
      await ok(
        await page.request.put(`${base}/sheets/S${String(s)}/tables/T${String(s)}_${String(n)}`, {
          // The name begins with digits: beside a number without a gap the two read as one word.
          data: { nameL10n: { en: `9.05 Unit ${String(n)}` }, ordinal: n, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 5 },
        }),
        `table ${String(s)}.${String(n)}`,
      );
    }
  }

  return `/admin/templates/${String(template.templateId)}/versions/${String(version.versionId)}`;
}

interface Row {
  readonly no: string;
  /** From the last pixel of the number's text to the first pixel of the name's text. */
  readonly gap: number;
  readonly nameLeft: number;
}

/** The boxes of the TEXTS, not of their elements: a text wider than its element was the fault. */
async function rowsOf(page: Page): Promise<Row[]> {
  return page.getByRole('tree').evaluate((tree) => {
    const textBox = (node: Element): DOMRect => {
      const range = document.createRange();
      range.selectNodeContents(node);
      return range.getBoundingClientRect();
    };
    return [...tree.querySelectorAll('.ecr-tnav-item')].flatMap((item) => {
      const no = item.querySelector('.ecr-tnav-no');
      const name = item.querySelector('.ecr-tnav-name');
      if (no === null || name === null) return [];
      const left = textBox(name).left;
      return [{ no: (no.textContent ?? '').trim(), gap: left - textBox(no).right, nameLeft: left }];
    });
  });
}

/** Every size of the window, scheme and size of the text; `expected` - numbers that must be among the measured ones. */
async function check(page: Page, expected: readonly string[]): Promise<void> {
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    for (const scheme of ['light', 'dark']) {
      for (const size of ['normal', 'xlarge']) {
        await page.evaluate(
          ([s, z]) => {
            document.documentElement.setAttribute('data-mantine-color-scheme', s ?? '');
            document.documentElement.setAttribute('data-ecr-text-size', z ?? '');
          },
          [scheme, size],
        );
        const where = `${String(width)} px, ${scheme}, ${size}`;
        const rows = await rowsOf(page);
        expect(rows.map((row) => row.no), where).toEqual(expect.arrayContaining([...expected]));
        expect.soft(rows.filter((row) => row.gap < MinGap).map((row) => `${row.no}: ${row.gap.toFixed(1)} px`), `${where}: too near the name`).toEqual([]);
        const lefts = rows.map((row) => row.nameLeft);
        expect.soft(Math.max(...lefts) - Math.min(...lefts), `${where}: names do not begin on one line`).toBeLessThan(1);
      }
    }
  }
}

test.describe('C09 tree numbers', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand, nothing to check. Stand: tools/e2e-stand.ps1.');

  test('C09 template builder: 1.1, 10.9, 10.15 and 12.100 stand whole before their names', async ({ page }) => {
    test.setTimeout(300_000);
    await signIn(page);
    await page.goto(await arrange(page));
    const tree = page.getByTestId('ctor-tree').getByRole('tree');
    await expect(tree).toBeVisible({ timeout: 60_000 });
    for (const code of ['S1', 'S10', 'S12']) {
      const sheet = tree.locator(`[data-ctor-node="s:${code}"]`);
      if ((await sheet.getAttribute('aria-expanded')) !== 'true') await sheet.click();
      await expect(sheet).toHaveAttribute('aria-expanded', 'true');
    }

    await check(page, ['1.1', '10.9', '10.15', '12.100']);
  });

  test('C09 document: the numbers of the list of tables stand whole before their names', async ({ page }) => {
    test.skip(DocumentId === '', 'ECR_E2E_OPTIONAL: the stand has no document.');
    test.slow();
    await signIn(page);
    await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}`);
    await expect(page.getByTestId('table-navigator').getByRole('treeitem').nth(90)).toBeAttached({ timeout: 60_000 });

    // Here a number is the plain place of the table in the sheet (`tableNumber`), without a dot.
    await check(page, ['1', '9', '10', '91']);
  });
});
