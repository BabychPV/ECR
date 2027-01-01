import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { ok, OwnWorld, signedInAsAdmin } from './ownWorld';

/**
 * F354, F366: the number of the permits to renew on the button "My tasks", against the real server: permits that end soon in a document of the run.
 * The number comes by itself, it is the one of the list, and who may not renew permits gets neither.
 *
 * What the server says while it doesn't know the whole number needs a busy database: those answers are held in the browser, and the names of the cases
 * say so.
 */
const Enabled = (process.env['ECR_E2E_DOCUMENT'] ?? '') !== '';

/** The server remembers the places of permits: what it knew before the permits of this run serves one more minute at most. */
const MemoryMs = 150_000;

const Tasks = '/api/v1/me/permit-tasks';
const isTasks = (url: URL): boolean => url.pathname === Tasks;

interface PermitTasks {
  readonly items: readonly { readonly id: number; readonly number: string }[];
  readonly hasMore: boolean;
  readonly isPartial: boolean;
}

/** `days` from today, as the API takes a date. */
const inDays = (days: number): string => new Date(Date.now() + days * 86_400_000).toISOString().slice(0, 10);

/** Days to the end of a permit that isn't to be renewed yet. */
const Lasting = 60;

function column(header: string, dataType: 'String' | 'Lookup', ordinal: number, lookupRegistryDefId: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: null, scale: null,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId, styleId: null, unitId: null,
  };
}

const button = (page: Page) => page.getByRole('button', { name: 'My tasks' });
const number = (page: Page) => button(page).locator('[data-my-tasks-waiting]');
const section = (page: Page) => page.getByTestId('my-tasks-permits');

test.describe('The number of the permits to renew', () => {
  test.skip(!Enabled, 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');
  test.describe.configure({ timeout: 240_000 });

  let admin: Page;
  let world: OwnWorld;
  let renews: Page;
  let reads: Page;

  /** The permits of the run that end soon, the nearest end first. */
  let ending: number[];

  const values = (typeCode: string, name: string, endsInDays: number) => ({
    typeCode, number: `E2E-CNT-${name}-${world.run}`, location: 'E2E site', issueDate: inDays(-200), validFrom: inDays(-200), validTo: inDays(endsInDays),
    reportingFlags: { form300: false, form301: false, form302: false, tox: false },
  });

  async function permit(api: APIRequestContext, typeCode: string, name: string): Promise<number> {
    const { id } = await ok<{ id: number }>(
      await api.post('/api/v1/permits', {
        data: values(typeCode, name, Lasting),
      }), `permit ${name}`);
    await ok(await api.post(`/api/v1/permits/${String(id)}/activate`), `activation of ${name}`);

    return id;
  }

  /** A cell takes only a permit valid on the last day of its month, so the nearer end comes when the permit is in the document already. */
  async function endSooner(api: APIRequestContext, typeCode: string, id: number, name: string, endsInDays: number): Promise<void> {
    const { rowVersion } = await ok<{ rowVersion: string }>(await api.get(`/api/v1/permits/${String(id)}`), `permit ${name} read`);
    const { typeCode: _, ...rest } = values(typeCode, name, endsInDays);
    await ok(await api.put(`/api/v1/permits/${String(id)}`, { data: { ...rest, actualEnd: null, rowVersion } }), `nearer end of ${name}`);
  }

  /** A type of permits with three of them: one in the header of a document, two in its rows. */
  async function arrange(api: APIRequestContext): Promise<number> {
    const typeCode = `E2E_CNT_${world.run}`;
    const type = await ok<{ rowVersion: string; nameL10n: Record<string, string> }>(
      await api.post('/api/v1/permit-types', { data: { code: typeCode, category: 'Water', nameL10n: { en: `E2E counter ${world.run}` } } }), 'type');
    const name = {
      code: 'Name', nameL10n: { en: 'Name' }, dataType: 'String', unitId: null, required: true, key: true, group: null, precision: null, scale: null,
      listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, order: 1,
    };
    const draft = await ok<{ rowVersion: string }>(
      await api.put(`/api/v1/permit-types/${typeCode}`, {
        data: {
          category: 'Water', nameL10n: type.nameL10n, rowVersion: type.rowVersion, rules: [],
          tables: [{ code: 'Limits', nameL10n: { en: 'Limits' }, order: 1, columns: [name], rules: [] }],
        },
      }), 'draft of the type');
    await ok(await api.post(`/api/v1/permit-types/${typeCode}/publish`, { data: { reason: `e2e: ${world.run}`, rowVersion: draft.rowVersion } }), 'type published');

    const registries = await ok<{ id: number; code: string }[]>(await api.get('/api/v1/registries?includePermitHeaders=true'), 'registries');
    const registryId = registries.find((one) => one.code.toUpperCase() === `PRM_${typeCode}`)?.id;
    if (registryId === undefined) throw new Error(`no registry of the permits of ${typeCode}`);

    const version = await world.template();
    await ok(await api.put(`${version.base}/sheets/Main`, { data: { nameL10n: { en: 'Main' }, ordinal: 0, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
    const table = await ok<{ id: number }>(
      await api.put(`${version.base}/sheets/Main/tables/Water`, {
        data: { nameL10n: { en: 'Water use' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 10 },
      }), 'table');
    await ok(await api.put(`${version.base}/tables/${String(table.id)}/columns/Note`, { data: column('Note', 'String', 0, null) }), 'column Note');
    await ok(await api.put(`${version.base}/tables/${String(table.id)}/columns/PermitCol`, { data: column('Permit', 'Lookup', 1, registryId) }), 'column PermitCol');
    await ok(
      await api.put(`${version.base}/header-fields/PermitNo`, {
        data: { dataType: 'Lookup', isRequired: false, labelL10n: { en: 'Permit number' }, lookupRegistryDefId: registryId, ordinal: 0 },
      }), 'header field');
    await world.publish(version.base);
    const { projectId, documentId, periodKey } = await world.document(version.versionId);

    const inRow = await permit(api, typeCode, 'ROW');
    const inHeader = await permit(api, typeCode, 'HEAD');
    const later = await permit(api, typeCode, 'LATER');
    ending = [inHeader, inRow];

    const document = `/api/v1/documents/${String(documentId)}`;
    const header = await ok<{ version: string }>(await api.get(`${document}/header`), 'header');
    await ok(await api.patch(`${document}/header`, { data: { baseVersion: header.version, fields: [{ code: 'PermitNo', value: inHeader, isEmpty: false }] } }), 'permit in the header');
    const tables = await ok<{ tableInstanceId: number }[]>(await api.get(`${document}/tables?periodKey=${String(periodKey)}`), 'tables');
    await ok(
      await api.patch(`${document}/cells`, {
        data: {
          tableInstanceId: tables[0]?.tableInstanceId, periodKey, origin: 'UserEdit',
          rows: [inRow, later].map((value, i) => ({ rowKey: `P${String(i + 1)}`, baseVersion: null, cells: [{ columnCode: 'PermitCol', value }] })),
        },
      }), 'permits in rows');
    await endSooner(api, typeCode, inRow, 'ROW', 20);
    await endSooner(api, typeCode, inHeader, 'HEAD', 10);

    return projectId;
  }

  test.beforeAll(async ({ browser }) => {
    if (!Enabled) return;
    test.setTimeout(240_000);
    admin = await signedInAsAdmin(browser);
    world = new OwnWorld(browser, admin.request, 'Cnt');
    const projectId = await arrange(admin.request);
    for (const [name, more] of [['renews', ['Registry.EditData']], ['reads', []]] as const) {
      const role = await world.role(name, ['Document.View', 'Registry.View', ...more]);
      await world.grant(role.id, [{ resourceKind: 'Project', resourceId: projectId, level: 'Read', isDeny: false }]);
      const page = await world.person(name, role.code);
      if (name === 'renews') renews = page;
      else reads = page;
    }

    // Only the short answer is asked for: the exact list would tell the memory of the server what the button is to find by itself.
    await expect
      .poll(async () => (await ok<PermitTasks>(await renews.request.get(`${Tasks}?limit=50&counter=true`), 'number')).items.map((one) => one.id), {
        message: 'the server does not count the permits that end soon', timeout: MemoryMs, intervals: [1_000, 3_000, 5_000],
      })
      .toEqual(ending);
  });

  test.afterAll(async () => {
    if (!Enabled) return;
    test.setTimeout(120_000);
    // A published type and an active permit stay, the API doesn't delete them; without the document no permit of the run is anybody's task.
    await (world as OwnWorld | undefined)?.remove();
    for (const page of [admin, renews, reads]) await (page as Page | undefined)?.context().close();
  });

  test('comes by itself, without the list, and is the number of its rows', async () => {
    const asked: string[] = [];
    renews.on('request', (request) => {
      const url = new URL(request.url());
      if (isTasks(url)) asked.push(url.search);
    });
    await renews.goto('/');
    await expect(number(renews)).toHaveText('2', { timeout: 60_000 });
    await expect(number(renews)).toHaveAccessibleName('2 tasks waiting for you');
    await expect(renews.getByRole('dialog')).toHaveCount(0);
    expect(asked.length, 'nobody asked for the number').toBeGreaterThan(0);
    expect(asked.filter((search) => !search.includes('counter=true')), 'the number needed the whole list').toEqual([]);

    const exact = renews.waitForResponse((response) => isTasks(new URL(response.url())) && !response.url().includes('counter=true'));
    await button(renews).click();
    expect((await exact).status()).toBe(200);
    const rows = section(renews).locator('[data-expiring-permit]');
    await expect(rows).toHaveCount(ending.length, { timeout: 30_000 });
    expect(await rows.evaluateAll((all) => all.map((row) => Number(row.getAttribute('data-expiring-permit'))))).toEqual(ending);
    await expect(section(renews).locator('[data-section-count]')).toHaveText('2');
    await expect(renews.locator('[data-my-tasks-waiting]')).toHaveText('2');
  });

  test('who may only read permits gets neither the number nor the list', async () => {
    for (const query of ['?limit=50&counter=true', '?limit=50']) {
      expect((await reads.request.get(`${Tasks}${query}`)).status(), `the server answers ${query}`).toBe(403);
    }

    const asked: string[] = [];
    reads.on('request', (request) => {
      if (isTasks(new URL(request.url()))) asked.push(request.url());
    });
    await reads.goto('/');
    await button(reads).click();
    // The drawer has read the tasks of the person: by then the button and the block of the permits would have asked for theirs.
    await expect(reads.getByRole('dialog').getByText('No jobs yet')).toBeVisible({ timeout: 60_000 });
    expect(asked, 'permits are asked for without the right to renew them').toEqual([]);
    await expect(reads.locator('[data-my-tasks-waiting]')).toHaveCount(0);
    await expect(section(reads)).toHaveCount(0);
  });

  test('"+" while the server still searches, then the whole number (first answer held in the browser)', async () => {
    let held = 0;
    await renews.route(isTasks, async (route) => {
      const real = (await (await route.fetch()).json()) as PermitTasks;
      held += 1;
      await route.fulfill({ json: { ...real, items: real.items.slice(0, 1), isPartial: true } });
    });
    await renews.goto('/');
    await expect(number(renews)).toHaveText('1+', { timeout: 60_000 });
    expect(held).toBeGreaterThan(0);

    // Nobody touches the page: it asks again by itself while the number is not the whole one.
    await renews.unroute(isTasks);
    await expect(number(renews)).toHaveText('2', { timeout: 60_000 });
  });

  test('"?" when the number can not be read, then the number (failure held in the browser)', async () => {
    await renews.route(isTasks, (route) => route.fulfill({ status: 500, contentType: 'application/problem+json', body: JSON.stringify({ status: 500, title: 'held' }) }));
    await renews.goto('/');
    await expect(number(renews)).toHaveText('?', { timeout: 60_000 });

    await renews.unroute(isTasks);
    await expect(number(renews)).toHaveText('2', { timeout: 60_000 });
  });
});
