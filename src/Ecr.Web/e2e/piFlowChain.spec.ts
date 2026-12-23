import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * PI-FLOW-B (`D-600`, AC-3 / AC-4): «звідки дані» у справжньому браузері.
 *
 * 1. **Граф** (`/admin/dependency-graph`): справжня відповідь сервера стенда, до якої підмішано джерело `PI_AIR`, сутність
 *    «атрибут шаблону» `Flare_T › Volume` і ребра `collects` до першого шаблону (живого PI на стенді немає) — у шторці
 *    шаблону є блок «Collected from sources» з підписом «вид · власник › код» і доказом мапінгу.
 * 2. **«Show chain»** у редакторі звітного набору: набір створюється справжнім сервером (чернетка, код унікальний на
 *    прогін); перший виклик ланцюга — справжній ендпоінт (`200`, гілка джерела на екрані); другий — записана форма
 *    відповіді з методологією, її входом і сутністю PI (сервер стенда сутностей PI не має).
 *
 * ⚠ Набір лишається на стенді чернеткою (видалення чернетки — окрема дія; тут не потрібна). Знімки — у
 * `ECR_E2E_REPORT_DIR` (якщо задано) і в `test-results`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';

const Collector = {
  sourceId: 9_000_001,
  sourceCode: 'PI_AIR',
  entityId: 9_000_070,
  entityKind: 'TemplateAttribute',
  ownerCode: 'Flare_T',
  entityCode: 'Volume',
  sourceField: 'Value',
};

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function shot(page: Page, name: string): Promise<void> {
  const dir = ReportDir === '' ? test.info().outputDir : ReportDir;
  mkdirSync(dir, { recursive: true });
  await page.screenshot({ path: path.join(dir, `pi-flow-b-${name}.png`) });
}

test.describe('piFlowChain: збір у графі і «Show chain» звітного набору (D-600)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  // ✎ fx-e2e-b63 (e2e 48753526676): граф перечитує `/dependency-graph` і після останньої перевірки першого тесту; підміна над
  // `route.fetch`, що летіла в цю мить, падала «route.fetch: Test ended» і валила НАСТУПНИЙ тест («Show chain»). Як у
  // staleResultsFlow (RC b18): зняти підміни в кінці тесту, ігноруючи ті, що в польоті.
  test.afterEach(async ({ page }) => {
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('piFlowChain: шаблон у графі показує, з якого джерела і якої сутності PI його наповнює збір', async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1366, height: 768 });
    // Its own template: taking «the first one of the stand» made this test depend on what other specs had left there - moved to another part of
    // the run it found none and was skipped without a word (ci-e2e-shard-balance).
    const templateId = 9_000_100;
    await page.route(/\/api\/v1\/dependency-graph$/, async (route) => {
      const response = await route.fetch();
      const body = (await response.json()) as {
        nodes: { kind: string; id: number; code: string; entityKind?: string | null; ownerCode?: string | null }[];
        edges: unknown[];
        levels: { level: number; templateIds: number[] }[];
      };
      body.levels.push({ level: 0, templateIds: [templateId] });
      body.nodes.push(
        { kind: 'template', id: templateId, code: 'E2E_FLOW_T' },
        { kind: 'source', id: Collector.sourceId, code: Collector.sourceCode },
        { kind: 'sourceEntity', id: Collector.entityId, code: Collector.entityCode, entityKind: Collector.entityKind, ownerCode: Collector.ownerCode },
      );
      const edge = (fromKind: string, fromId: number, toKind: string, toId: number, detail: string | null) => ({
        kind: 'collects', fromKind, fromId, toKind, toId, scope: 'all', monthMask: 0, evidenceTotal: 1,
        evidence: [{ source: detail === null ? 'membership' : 'entityFieldMap', id: 1, versionId: null, detail }],
      });
      body.edges.push(
        edge('source', Collector.sourceId, 'sourceEntity', Collector.entityId, null),
        edge('sourceEntity', Collector.entityId, 'template', templateId, 'T.VOL ← Value'),
      );
      await route.fulfill({ response, json: body });
    });

    await signIn(page);
    await page.goto('/admin/dependency-graph');
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible({ timeout: 30_000 });

    const node = page.locator(`[data-template-id="${String(templateId)}"]`).first();
    await node.click();
    const block = page.locator('[data-graph-collected]');
    await expect(block).toBeVisible({ timeout: 30_000 });
    await expect(block).toContainText('PI_AIR');
    await expect(block).toContainText('Flare_T › Volume');
    await expect(block).toContainText('T.VOL ← Value');
    await shot(page, 'graph-collected');
  });

  test('piFlowChain: «Show chain» — справжній ендпоінт і ланцюг до сутності PI', async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1600, height: 900 });
    await signIn(page);

    const code = `E2eChain${String(Date.now() % 10_000_000)}`;
    const created = await page.request.post('/api/v1/report-datasets', {
      data: {
        schema: 1,
        code,
        name: { en: 'Chain e2e' },
        columns: [{ code: 'Volume', kind: 1 }],
        sources: [{ templateCode: 'E2E_CHAIN_T', sheetCode: 'S', tableCode: 'T', shape: 0, map: { Volume: { kind: 0, column: 'VOL' } } }],
      },
    });
    expect(created.status(), await created.text()).toBe(200);
    const { datasetId } = (await created.json()) as { datasetId: number };

    // 1) Справжній сервер: колонки VOL у шаблоні немає — гілка є, колонка позначена як службова.
    const real = page.waitForResponse((r) => r.url().includes(`/api/v1/report-datasets/${String(datasetId)}/column-chain`));
    await page.goto(`/admin/report-datasets/${String(datasetId)}`);
    await page.locator('[data-matrix-cell="Volume:1"]').click({ timeout: 30_000 });
    await page.locator('[data-show-chain]').click();
    expect((await real).status()).toBe(200);
    const dialog = page.locator('[data-column-chain]');
    await expect(dialog.locator('[data-chain-branch="1"]')).toContainText('E2E_CHAIN_T');
    await expect(dialog.locator('[data-chain-column="VOL"]')).toBeVisible();
    await page.keyboard.press('Escape');

    // 2) Записана форма відповіді з методологією і сутністю PI (на стенді сутностей PI немає).
    await page.route(/\/column-chain\?/, (route) =>
      route.fulfill({
        json: {
          datasetId,
          columnCode: 'Volume',
          fromDraft: true,
          branches: [
            {
              sourceOrdinal: 1, label: null, templateCode: 'HSE400', sheetCode: 'S', tableCode: 'T', mapKind: 'column', value: null, joinKind: null,
              columns: [
                {
                  columnCode: 'TONS', found: true, collectedBy: [],
                  writtenBy: [{ id: 3, code: 'FLARE_M', outputCode: 'tons', inputs: [{ fieldCode: 'VOL', collectedBy: [Collector] }] }],
                },
              ],
            },
          ],
        },
      }),
    );
    // Перезавантаження: кеш запитів сторінки не віддасть попередню (справжню) відповідь замість записаної.
    await page.reload();
    await page.locator('[data-matrix-cell="Volume:1"]').click({ timeout: 30_000 });
    await page.locator('[data-show-chain]').click();
    const input = page.locator('[data-column-chain] [data-chain-input="VOL"]');
    await expect(input).toContainText('PI_AIR', { timeout: 30_000 });
    await expect(input).toContainText('Flare_T › Volume');
    await expect(page.locator('[data-column-chain]')).toContainText('FLARE_M');
    await shot(page, 'show-chain');
  });
});
