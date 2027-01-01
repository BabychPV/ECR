import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Locator, type Page } from '@playwright/test';

/**
 * F294 (mock-up `sources-2812`): geometry of the Sources page with 30 connections and 300 items, in English, Russian and Kazakh, at 1366
 * and 1600: nothing goes sideways, the column titles are read whole, "Read now" stays inside the window; the page asks for the same number
 * of things with 300 items as with 3. Then the pictures of the page (ru, light and dark) over a small invented world.
 *
 * Only reading answers are replaced by routes; the stand is not changed. Run: `e2e-stand` with `grep: sourcesPageGeometry`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? 'test-results';
const HasStand = (process.env['ECR_E2E_PERIOD'] ?? '') !== '';
const Hour = 3_600_000;
const ago = (hours: number): string => new Date(Date.now() - hours * Hour).toISOString();

type Row = Record<string, unknown>;

const connection = (id: number, code: string, name: string, over: Row = {}): Row => ({
  authMode: 'Service',
  catalog: null,
  code,
  collectionSchedules: 0,
  credentialsState: 'Ok',
  endpoint: 'https://pi.example.invalid/piwebapi',
  hasSecret: false,
  id,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: name, ru: name, kz: name },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 10,
  transport: 'PiSqlClient',
  ...over,
});

const item = (id: number, source: Row, name: string, over: Row = {}): Row => ({
  code: `ITEM_${String(id)}`,
  dataSourceCode: source['code'],
  dataSourceId: source['id'],
  displayName: name,
  entityPath: null,
  gapOverDays: null,
  id,
  isActive: true,
  keyAttribute: 'Unit',
  kind: 'TemplateView',
  lastRun: { errorMessage: null, finishedAt: ago(2), pointsRetrieved: 28_800, startedAt: ago(2), status: 'Succeeded' },
  oldestGap: null,
  onMissingInSource: 'MarkOrphaned',
  registryDefId: null,
  target: null,
  transport: source['transport'],
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
  ...over,
});

const calculation = (id: number, code: string, methodology: string): Row => ({
  kind: 'Calculation',
  id,
  code,
  nameL10n: null,
  methodologyId: 9,
  methodologyCode: methodology,
});

interface World { readonly connections: Row[]; readonly items: Row[] }

/** Many: long names without spaces, all states of a row in turn. */
function many(connections: number, itemsEach: number): World {
  const sources = Array.from({ length: connections }, (_, index) =>
    connection(900_001 + index, `E2E_MANY_${String(index)}`, `Demonstration_measuring_system_of_plant_number_${String(index)}`),
  );
  const states: Row[] = [
    { lastRun: { errorMessage: JSON.stringify({ k: 'jobs.collectionTimeout', p: { minutes: '15' } }), finishedAt: ago(50), pointsRetrieved: 0, startedAt: ago(50), status: 'Failed' }, oldestGap: ago(50) },
    { gapOverDays: 45, oldestGap: ago(45 * 24) },
    { lastRun: { errorMessage: null, finishedAt: ago(3), pointsRetrieved: 0, startedAt: ago(3), status: 'Succeeded' } },
    { lastRun: null },
    { oldestGap: ago(30), scheduleOff: true },
    { isActive: false },
    { target: calculation(1, 'STACK_FUEL_GAS_HOURLY_AVERAGE_FLOW_OF_THE_UNIT', 'STACK_FUEL_GAS_MASS_BALANCE') },
  ];

  return {
    connections: sources,
    items: sources.flatMap((source, c) =>
      Array.from({ length: itemsEach }, (_, index) =>
        item(
          900_001 + c * itemsEach + index,
          source,
          `Demonstration_Unit_Combustion_Chamber_Temperature_Hourly_Average_${String(c)}_${String(index)}`,
          states[index % states.length],
        ),
      ),
    ),
  };
}

function small(): World {
  const main = connection(900_001, 'PI_MAIN', 'PI System — установка 1', { collectionSchedules: 3 });
  const second = connection(900_002, 'PI_SECOND', 'PI System — установка 2', { credentialsState: 'Rejected' });
  const lab = connection(900_003, 'LAB', 'Лаборатория', { transport: 'Sql' });
  const old = connection(900_004, 'ARCHIVE', 'Архивный сервер', { isActive: false, sourceEntities: 0 });

  return {
    connections: [main, second, lab, old],
    items: [
      item(900_001, main, 'Расход топливного газа', { target: calculation(1, 'STACK_FUEL_GAS', 'STACK_BALANCE') }),
      item(900_002, main, 'Температура камеры', {
        lastRun: { errorMessage: JSON.stringify({ k: 'jobs.collectionTimeout', p: { minutes: '15' } }), finishedAt: ago(50), pointsRetrieved: 0, startedAt: ago(50), status: 'Failed' },
        oldestGap: ago(50),
        target: calculation(2, 'CHAMBER_LIMITS', 'CHAMBER_LIMITS'),
      }),
      item(900_003, main, 'События факела', { kind: 'EventTemplate', gapOverDays: 45, oldestGap: ago(45 * 24) }),
      item(900_004, main, 'Перечень установок', {
        kind: 'ElementTemplate',
        registryDefId: 1,
        target: { kind: 'Registry', id: 1, code: 'UNITS', nameL10n: { values: { en: 'Units', ru: 'Установки' } }, methodologyId: null, methodologyCode: null },
      }),
      item(900_005, second, 'Давление на линии', {
        lastRun: { errorMessage: null, finishedAt: ago(3), pointsRetrieved: 0, startedAt: ago(3), status: 'Succeeded' },
      }),
      item(900_008, second, 'Расход воды', {
        lastRun: { errorMessage: null, finishedAt: ago(30), pointsRetrieved: 1_440, startedAt: ago(30), status: 'Succeeded' },
        oldestGap: ago(30),
        scheduleOff: true,
      }),
      item(900_006, lab, 'Анализы состава', { lastRun: null }),
      item(900_007, lab, 'Старые анализы', { isActive: false }),
    ],
  };
}

/** The same connections and items on a day without problems. */
function calm(): World {
  const { connections, items } = small();

  return {
    connections: connections.map((source) => ({ ...source, credentialsState: 'Ok' })),
    items: items.map((entry) => ({
      ...entry,
      gapOverDays: null,
      lastRun: { errorMessage: null, finishedAt: ago(1), pointsRetrieved: 1_440, startedAt: ago(1), status: 'Succeeded' },
      oldestGap: null,
      scheduleOff: false,
    })),
  };
}

/** Reads of the first items, one in each state. */
function reads({ connections, items }: World): Row[] {
  return items.slice(0, 12).map((entry, index) => ({
    dataSourceCode: connections.find((source) => source['id'] === entry['dataSourceId'])?.['code'],
    dataSourceId: entry['dataSourceId'],
    durationMs: 61_000,
    finishedAt: ago(index + 1),
    hasError: index % 4 > 1,
    id: 900_001 + index,
    isCatchUp: index % 3 === 0,
    pointsRetrieved: 28_800,
    rangeFrom: index > 9 ? lastYear(20) : ago(index + 170),
    rangeTo: index > 9 ? lastYear(28) : ago(index + 1),
    sourceEntityCode: entry['code'],
    sourceEntityId: entry['id'],
    sourceEntityName: entry['displayName'],
    startedAt: index > 9 ? lastYear(28) : ago(index + 1),
    status: ['Succeeded', 'Degraded', 'Failed', 'Running'][index % 4],
    triggeredByUserId: null,
  }));
}

/** A moment of last year, whatever the day is: its date is shown with the year, the longest the list has. */
const lastYear = (day: number): string => new Date(Date.UTC(new Date().getUTCFullYear() - 1, 11, day, 12)).toISOString();

/** What was read and did not reach the cells. */
function refusals({ connections, items }: World): Row[] {
  return items.slice(0, 6).map((entry, index) => ({
    at: ago(index + 1),
    dataSourceCode: connections.find((source) => source['id'] === entry['dataSourceId'])?.['code'],
    details: index % 2 === 0 ? null : JSON.stringify({ k: 'jobs.collectionPageLimit', p: { path: 'Flow', pages: '10', limit: '50000', cursor: '2026-12-01', to: '2026-12-08' } }),
    id: 900_001 + index,
    periodKey: 202_611,
    sourceEntityCode: entry['code'],
    sourceEntityId: entry['id'],
    sourceEntityName: entry['displayName'],
    // The longest reasons of the three languages among them.
    status: ['RegistryExternalKeyRelinked', 'SourceDataRefused', 'RegistryConflictKeptManual', 'RegistryElementUnlinked'][index % 4],
  }));
}

/** Nothing of a table is behind a scroll of its own. */
async function tableFits(page: Page, where: string): Promise<void> {
  const hidden = await page.locator('[data-sources-pane] table').evaluateAll((tables) =>
    tables.map((table) => {
      let over = 0;
      for (let box = table.parentElement; box !== null && box.dataset['sourcesPane'] === undefined; box = box.parentElement) {
        over = Math.max(over, box.scrollWidth - box.clientWidth);
      }

      return over;
    }),
  );
  expect(hidden.filter((over) => over > 1), `${where}: columns behind a scroll`).toEqual([]);
}

/** The chain of an item stands as one row of equal boxes. */
async function chainIsEven(page: Page, where: string): Promise<void> {
  const boxes = await page.locator('[data-source-entity-chain] > li:not([data-aside]) > div').evaluateAll((elements) =>
    elements.map((element) => {
      const { top, height } = element.getBoundingClientRect();

      return { top: Math.round(top), height: Math.round(height) };
    }),
  );
  const tops = [...new Set(boxes.map((box) => box.top))];
  for (const top of tops) {
    expect(new Set(boxes.filter((box) => box.top === top).map((box) => box.height)).size, `${where}: heights of the chain ${JSON.stringify(boxes)}`).toBe(1);
  }
}

/** Every hour for what is read; switched off for the item that says so; nothing for an inactive one. */
function schedules({ connections, items }: World): Row[] {
  return items.filter((entry) => entry['isActive'] !== false).map((entry) => ({
    cron: '0 0 * * * ?',
    dataSourceCode: connections.find((source) => source['id'] === entry['dataSourceId'])?.['code'],
    dataSourceId: entry['dataSourceId'],
    dependsOnScheduleId: null,
    id: entry['id'],
    isEnabled: entry['scheduleOff'] !== true,
    lastError: null,
    lastErrorAt: null,
    lastRunAt: ago(2),
    lookbackDays: 7,
    rowVersion: 'AAAAAAAAB9E=',
    sourceEntityCode: entry['code'],
    sourceEntityId: entry['id'],
    sourceEntityName: entry['displayName'],
  }));
}

/** Answers of the lists come from `world`; returns the reading requests of the page. */
async function serve(page: Page, world: () => World): Promise<string[]> {
  const asked: string[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (/^\/api\/v1\/(sources|data-sources|collection-|registries|source-deletions|external-calc|calc)/.test(url.pathname)) asked.push(url.pathname);
  });
  await page.route(/\/api\/v1\/data-sources$/, (route) => route.fulfill({ json: world().connections }));
  await page.route(/\/api\/v1\/sources$/, (route) => route.fulfill({ json: world().items }));
  await page.route(/\/api\/v1\/collection-schedules(\?|$)/, (route) => {
    const code = new URL(route.request().url()).searchParams.get('dataSource');

    return route.fulfill({ json: schedules(world()).filter((entry) => code === null || entry['dataSourceCode'] === code) });
  });
  await page.route(/\/api\/v1\/collection-runs\/coverage-events(\?|$)/, (route) =>
    route.fulfill({ json: { items: refusals(world()), nextCursor: null, totalCount: null } }),
  );
  await page.route(/\/api\/v1\/collection-runs(\?|$)/, (route) => route.fulfill({ json: { items: reads(world()), nextCursor: null, totalCount: null } }));

  return asked;
}

async function noSideways(page: Page, where: string): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), `${where}: the page goes sideways`).toBeLessThanOrEqual(0);
}

/** A text for a screen reader takes no place on the screen: a table title of its own, the words beside the number of a connection. */
async function hiddenStaysHidden(page: Page, where: string): Promise<void> {
  const shown = await page.locator('[data-sources-pane] caption, [data-sources-nav] .ecr-src-count').evaluateAll((elements) =>
    elements
      .filter((element) => {
        const rect = element.getBoundingClientRect();

        return element.tagName === 'CAPTION' ? rect.height > 1 : rect.width > 48;
      })
      .map((element) => element.textContent ?? ''),
  );
  expect(shown, `${where}: texts for a screen reader are on the screen`).toEqual([]);
}

/** Every text of `texts` is inside its own box and inside the window. */
async function whole(texts: Locator, where: string): Promise<void> {
  const cut = await texts.evaluateAll((elements) =>
    elements
      .filter((element) => {
        const rect = element.getBoundingClientRect();

        return element.scrollWidth - element.clientWidth > 1 || rect.right > window.innerWidth + 1;
      })
      .map((element) => element.textContent ?? ''),
  );
  expect(cut, `${where}: cut texts`).toEqual([]);
}

test.describe('sourcesPageGeometry: the Sources page as drawn', () => {
  test.skip(!HasStand, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('sourcesPageGeometry: 30 connections and 300 items stand without a sideways scroll in three languages', async ({ page }) => {
    test.setTimeout(300_000);
    let world = many(1, 3);
    await signIn(page);
    const asked = await serve(page, () => world);

    // Requests on opening do not grow with the number of connections and items.
    await page.goto('/admin/sources');
    await expect(page.locator('[data-connection-entity]')).toHaveCount(3, { timeout: 30_000 });
    await page.waitForLoadState('networkidle');
    const few = [...asked].sort();
    world = many(30, 10);
    asked.length = 0;
    await page.goto('/admin/sources');
    await expect(page.locator('[data-nav-connection]')).toHaveCount(30, { timeout: 30_000 });
    await expect(page.locator('[data-connection-entity]').first()).toBeVisible();
    await page.waitForLoadState('networkidle');
    expect([...asked].sort()).toEqual(few);

    // All 300 in one connection: both sets of columns draw 50 rows, not 300 with a list in each.
    world = many(1, 300);
    const only = String(world.connections[0]?.['code']);
    for (const columns of ['', '&columns=setup']) {
      await page.goto(`/admin/sources?panel=${only}${columns}`);
      await expect(page.locator('[data-sources-pane] tbody tr'), `300 items${columns}`).toHaveCount(50, { timeout: 30_000 });
      await noSideways(page, `300 items${columns}`);
    }
    world = many(30, 10);

    const first = String(world.connections[0]?.['code']);
    try {
      for (const language of ['en', 'ru', 'kz'] as const) {
        await setLanguage(page, language);
        for (const width of [1366, 1600]) {
          await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
          const places = [
            ['all', '/admin/sources', '[data-connection-entity]'],
            ['connection', `/admin/sources?panel=${first}`, '[data-connection-page] [data-connection-entity]'],
            ['setup', `/admin/sources?panel=${first}&columns=setup`, '[data-entities-tab] tbody tr'],
            ['item', '/admin/sources?entity=900001', '[data-source-entity-page]'],
            ['runs', '/admin/sources?tab=runs', '[data-run-open]'],
            ['notApplied', '/admin/sources?tab=notApplied', '[data-coverage-events-panel] tbody tr'],
          ] as const;
          for (const [place, address, ready] of places) {
            const where = `${language} ${String(width)} ${place}`;
            await page.goto(address);
            await expect(page.locator(ready).first(), where).toBeVisible({ timeout: 30_000 });
            await noSideways(page, where);
            await hiddenStaysHidden(page, where);
            await whole(page.locator('[data-sources-pane] th'), where);
            await whole(page.locator('[data-sources-pane] button, [data-sources-pane] [role="tab"]'), where);
            await whole(page.locator('[data-run-open] *'), where);
            if (place === 'runs' || place === 'notApplied') await tableFits(page, where);
            if (place === 'item') await chainIsEven(page, where);
            if (place === 'notApplied') {
              mkdirSync(ReportDir, { recursive: true });
              await page.screenshot({ path: path.join(ReportDir, `sources-notApplied-${String(width)}-${language}.png`) });
            }
          }
        }
      }
    } finally {
      await setLanguage(page, null);
    }
  });

  for (const scheme of ['light', 'dark'] as const) {
    test(`sourcesPageGeometry: pictures of the page, ru, ${scheme}`, async ({ browser }) => {
      test.setTimeout(240_000);
      const context = await browser.newContext({ colorScheme: scheme });
      const page = await context.newPage();
      mkdirSync(ReportDir, { recursive: true });
      await page.goto('/login');
      await page.evaluate((value: string) => localStorage.setItem('mantine-color-scheme-value', value), scheme);
      await signIn(page);
      // The scheme saved for the user wins over the local one: the answer about it is replaced, the user's own setting is not touched.
      await page.route(/\/api\/v1\/me\/preferences(\?|$)/, async (route) => {
        const real = (await (await route.fetch()).json()) as { key: string }[];
        await route.fulfill({ json: [...real.filter((entry) => entry.key !== 'theme'), { key: 'theme', value: scheme, updatedAt: ago(1) }] });
      });
      let world = small();
      await serve(page, () => world);
      await setLanguage(page, 'ru');
      try {
        for (const width of [1366, 1600]) {
          await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
          for (const [place, address, ready] of [
            ['all', '/admin/sources', '[data-connection-entity]'],
            ['all-calm', '/admin/sources', '[data-connection-entity]'],
            ['connection', '/admin/sources?panel=PI_MAIN', '[data-connection-page] [data-connection-entity]'],
            ['setup', '/admin/sources?panel=PI_MAIN&columns=setup', '[data-entities-tab] tbody tr'],
            ['item', '/admin/sources?entity=900002', '[data-source-entity-problem]'],
            ['runs', '/admin/sources?tab=runs', '[data-run-open]'],
            ['item-off', '/admin/sources?entity=900008', '[data-source-entity-problem] [data-schedule-off]'],
            ['notApplied', '/admin/sources?tab=notApplied', '[data-coverage-events-panel] tbody tr'],
            ['trash', '/admin/sources?view=trash', '[data-deleted-sources]'],
          ] as const) {
            world = place === 'all-calm' ? calm() : small();
            await page.goto(address);
            await expect(page.locator(ready).first(), place).toBeVisible({ timeout: 30_000 });
            await expect(page.locator('html')).toHaveAttribute('data-mantine-color-scheme', scheme);
            await page.waitForLoadState('networkidle');
            await noSideways(page, `${place} ${String(width)}`);
            await hiddenStaysHidden(page, `${place} ${String(width)}`);
            if (place.startsWith('item')) await chainIsEven(page, place);
            await page.screenshot({ path: path.join(ReportDir, `sources-${place}-${String(width)}-${scheme}-ru.png`) });
          }
        }
      } finally {
        await setLanguage(page, null);
        await context.close();
      }
    });
  }
});

async function setLanguage(page: Page, language: string | null): Promise<void> {
  const response =
    language === null
      ? await page.request.delete('/api/v1/me/preferences/language')
      : await page.request.put('/api/v1/me/preferences/language', { data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204, 404], `language: ${String(response.status())}`).toContain(response.status());
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я|Имя/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
