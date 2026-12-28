import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ integ-pi-wizard-inline-create (людина 13.12: «хочу щоб в цьому вікні я все одразу зробив а не стрибати»). AC-0:
 * FlareDailyReport_V → потоку ще немає → «+ New stream» на кроці 3 → потік створено й вибрано, майстер на тому ж кроці;
 * так само «+ New registry». Справжній браузер, справжній сервер стенда з його каталогом текстів і переліком методологій.
 *
 * Живого PI на стенді немає (каталог, колонки й перегляд — записана форма відповіді PI SQL Client, як у `piWizard.spec`).
 * ⛔ Стенд не змінюється: заведення сутності, потоку й довідника перехоплено й відповідено формою сервера; тест перевіряє
 * тіла цих запитів. Майстер закривається без «Create».
 *
 * Знімки 1366 і 1600 px — у `test-results` і, якщо задано, у `ECR_E2E_REPORT_DIR`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const EntityId = Number(process.env['ECR_E2E_PI_EVENTS_ENTITY'] ?? '0');
const Connection = 'E2E_PI_EF';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';

const View = 'FlareDailyReport_V';
const NewEntity = 990_001;
const NewStream = 990_002;
const NewRegistry = 990_003;

const Columns = [
  { name: 'EventId', dataType: 'String', isParameter: false, nullable: false, ordinal: 1, suggestedRole: 'Key' },
  { name: 'StartTime', dataType: 'DateTime', isParameter: false, nullable: false, ordinal: 2, suggestedRole: 'Start' },
  { name: 'Modified', dataType: 'DateTime', isParameter: false, nullable: false, ordinal: 3, suggestedRole: 'ChangedAt' },
  { name: 'Volume', dataType: 'Double', isParameter: false, nullable: true, ordinal: 4, suggestedRole: 'Value' },
];
const Rows = Array.from({ length: 5 }, (_, i) => [
  `EV-${String(i + 1)}`,
  `2026-11-0${String(i + 1)}T06:00:00Z`,
  `2026-11-0${String(i + 1)}T09:00:00Z`,
  12.5 * (i + 1),
]);

interface Recorded {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

async function mockPi(page: Page): Promise<Recorded[]> {
  const writes: Recorded[] = [];
  let streamCreated: { id: number; code: string; name: string } | null = null;
  let registryCreated: unknown = null;
  const record = (method: string, url: string, body: string | null): void => {
    writes.push({ method, path: new URL(url).pathname, body: body === null ? null : JSON.parse(body) });
  };

  await page.route(/\/api\/v1\/data-sources$/, async (route) => {
    if (route.request().method() !== 'GET') return route.fallback();
    const response = await route.fetch();
    const sources = (await response.json()) as { code: string; transport: string }[];
    await route.fulfill({
      response,
      json: sources.map((source) => (source.code === Connection ? { ...source, transport: 'PiSqlClient' } : source)),
    });
  });
  await page.route(/\/api\/v1\/data-sources\/\d+\/catalog/, (route) =>
    route.fulfill({
      json: { items: [{ code: View, displayName: View, path: null, kind: 'TemplateView', dataType: null, unitSymbol: null }], nextCursor: null },
    }),
  );
  await page.route(/\/api\/v1\/data-sources\/\d+\/objects\/columns/, (route) => route.fulfill({ json: Columns }));
  await page.route(/\/api\/v1\/data-sources\/\d+\/objects\/preview/, (route) =>
    route.fulfill({
      json: {
        columns: Columns.map(({ name, dataType, suggestedRole }) => ({ name, dataType, suggestedRole })),
        rows: Rows,
        elapsedMs: 41,
        truncated: false,
      },
    }),
  );

  // Сутність збору: відповідь формою сервера, на стенді не заводиться.
  await page.route(/\/api\/v1\/sources(\/\d+\/(columns|stream-config))?$/, async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === 'GET' && url.pathname.endsWith('/stream-config')) {
      return route.fulfill({
        json: {
          dataSourceId: 0,
          sourceEntityId: NewEntity,
          eventIdColumn: 'EventId',
          keyColumns: ['EventId'],
          rangeColumn: 'StartTime',
          dateColumn: 'StartTime',
          modifiedColumn: 'Modified',
          query: null,
          viewColumns: [{ kind: 'Input', sourceName: 'Volume', columnName: 'Volume', dataType: 'Number', isVisible: true }],
        },
      });
    }
    if (request.method() === 'GET') return route.fallback();
    record(request.method(), request.url(), request.postData());
    if (request.method() === 'POST') return route.fulfill({ status: 201, json: { id: NewEntity, code: View } });
    return route.fulfill({ json: {} });
  });

  // Потоки: перелік — справжній (+ новий після створення); створення — перехоплено.
  await page.route(/\/api\/v1\/calc-subjects(\/streams)?$/, async (route) => {
    const request = route.request();
    if (request.method() === 'POST') {
      record('POST', request.url(), request.postData());
      const body = JSON.parse(request.postData() ?? '{}') as { code: string; name: string };
      streamCreated = { id: NewStream, code: body.code, name: body.name };
      return route.fulfill({ status: 201, json: { ...body, id: NewStream } });
    }
    const response = await route.fetch();
    const list = (await response.json()) as { items: unknown[] };
    const extra = streamCreated === null ? [] : [{ ...streamCreated, dataSourceCode: Connection, methodologyCode: 'E2E' }];
    return route.fulfill({ response, json: { ...list, items: [...list.items, ...extra] } });
  });

  // Методології — справжні; на порожньому стенді — одна з форми сервера (потік однаково не створюється).
  await page.route(/\/api\/v1\/methodologies$/, async (route) => {
    const response = await route.fetch();
    const list = (await response.json()) as unknown[];
    return route.fulfill({
      response,
      json: list.length > 0 ? list : [{ id: 1, code: 'E2E_METHOD', group: null, nameL10n: { en: 'E2E method' }, versions: [] }],
    });
  });

  // Довідники: перелік — справжній (+ новий); заведення й опис — перехоплено.
  await page.route(/\/api\/v1\/registries(\/[A-Za-z0-9_]+\/definition)?$/, async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === 'POST') {
      record('POST', request.url(), request.postData());
      const body = JSON.parse(request.postData() ?? '{}') as { code: string; nameL10n: Record<string, string> };
      return route.fulfill({
        status: 201,
        json: { id: NewRegistry, code: body.code, nameL10n: body.nameL10n, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'Manual', definitionVersion: 1 },
      });
    }
    if (request.method() === 'PUT' && url.pathname.endsWith('/definition')) {
      record('PUT', request.url(), request.postData());
      const body = JSON.parse(request.postData() ?? '{}') as { fields: { code: string; dataType: string; isKey: boolean }[] };
      registryCreated = {
        id: NewRegistry,
        code: decodeURIComponent(url.pathname.split('/')[4] ?? ''),
        nameL10n: { en: 'E2E inline registry' },
        fields: body.fields.map((field, index) => ({
          id: NewRegistry * 10 + index,
          code: field.code,
          dataType: field.dataType,
          nameL10n: { en: field.code },
          isRequired: false,
          isScopeField: field.isKey,
          lookupRegistryDefId: null,
          unitId: null,
        })),
        isHierarchical: false,
        isTemporal: false,
        sourceKind: 'Manual',
      };
      return route.fulfill({ json: { definitionVersion: 2 } });
    }
    if (request.method() !== 'GET' || url.pathname.endsWith('/definition')) return route.fallback();
    const response = await route.fetch();
    const list = (await response.json()) as unknown[];
    return route.fulfill({ response, json: registryCreated === null ? list : [...list, registryCreated] });
  });

  return writes;
}

test.describe('piWizardInline: «+ New stream» і «+ New registry» на кроці 3 майстра', () => {
  test.skip(EntityId === 0, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const viewport of [
    { width: 1366, height: 768 },
    { width: 1600, height: 900 },
  ]) {
    test(`piWizardInline: потік і довідник створено тут же — ${String(viewport.width)} px`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      const writes = await mockPi(page);
      await signIn(page);
      await page.goto(`/admin/sources?panel=${Connection}`);

      const card = page.locator(`[data-connection-page="${Connection}"]`);
      await expect(card).toBeVisible({ timeout: 30_000 });
      await card.locator(`[data-add-pi-data="${Connection}"]`).click();
      const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-wizard-steps]') });
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      await dialog.locator(`[data-wizard-item="${View}"]`).click();
      await dialog.locator('[data-wizard-next]').click();
      await expect(dialog.locator('[data-wizard-column="EventId"]')).toBeVisible();
      await dialog.locator('[data-wizard-next]').click();
      await expect(dialog.locator('[data-wizard-destination="Calc"]')).toBeVisible();

      // A: потоку немає → «+ New stream» → форма тут же, у кроці 3.
      await dialog.locator('[data-wizard-stream]').click();
      await page.getByRole('option', { name: '+ New stream' }).click();
      const form = dialog.locator('[data-wizard-inline="stream"]');
      await expect(form).toBeVisible();
      await expect(form.locator('[data-wizard-new-stream-code]')).toHaveValue(View);

      // Esc закриває лише форму, майстер лишається.
      await form.locator('[data-wizard-new-stream-name]').press('Escape');
      await expect(form).toHaveCount(0);
      await expect(dialog.locator('[data-wizard-destination="Calc"]')).toBeVisible();

      await dialog.locator('[data-wizard-stream]').click();
      await page.getByRole('option', { name: '+ New stream' }).click();
      await form.locator('[data-wizard-new-stream-methodology]').click();
      await page.getByRole('option').first().click();
      await shot(page, `stream-form-${String(viewport.width)}`);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await form.locator('[data-wizard-new-stream-create]').click();

      await expect(form).toHaveCount(0, { timeout: 30_000 });
      await expect(dialog.locator('[data-wizard-stream]')).toHaveValue(new RegExp(`^${View} — `));
      await expect(dialog.locator('[data-wizard-next]')).toBeEnabled();
      await shot(page, `stream-selected-${String(viewport.width)}`);
      const stream = writes.find((write) => write.path === '/api/v1/calc-subjects/streams');
      expect(stream?.body).toMatchObject({ code: View, sourceEntityId: NewEntity, eventIdColumn: 'EventId', rangeColumn: 'StartTime' });

      // B: «+ New registry» — поля з кроку 2, Key — ключове; довідник вибрано, колонки зіставлено.
      await dialog.locator('[data-wizard-dest-card="Registry"]').click();
      await dialog.locator('[data-wizard-registry]').click();
      await page.getByRole('option', { name: '+ New registry' }).click();
      const registryForm = dialog.locator('[data-wizard-inline="registry"]');
      await expect(registryForm.locator('[data-wizard-new-registry-field]')).toHaveCount(4);
      await shot(page, `registry-form-${String(viewport.width)}`);
      await registryForm.locator('[data-wizard-new-registry-create]').click();
      await expect(registryForm).toHaveCount(0, { timeout: 30_000 });
      await expect(dialog.locator('[data-wizard-registry-map]')).toBeVisible();
      await expect(dialog.locator('[data-wizard-next]')).toBeEnabled();
      await shot(page, `registry-selected-${String(viewport.width)}`);

      expect(writes.map((write) => `${write.method} ${write.path}`)).toEqual([
        'POST /api/v1/sources',
        `PUT /api/v1/sources/${String(NewEntity)}/columns`,
        'POST /api/v1/calc-subjects/streams',
        'POST /api/v1/registries',
        `PUT /api/v1/registries/${View}/definition`,
      ]);
    });
  }
});

async function shot(page: Page, name: string): Promise<void> {
  const file = `piwizard-inline-${name}.png`;
  await page.screenshot({ path: test.info().outputPath(file) });
  if (ReportDir !== '') {
    mkdirSync(ReportDir, { recursive: true });
    await page.screenshot({ path: path.join(ReportDir, file) });
  }
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
