import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import path from 'node:path';
import { expect, test, type APIRequestContext, type Browser, type Locator, type Page } from '@playwright/test';
import { removeDataSource } from './dataSourceCleanup';
import { ok, OwnWorld, signedInAsAdmin } from './ownWorld';

/**
 * F373: events that are gone from the source take their rows with them, but not many at once: a person is told how many, and confirms. The confirmation
 * is for the rows it was given for; when the source has changed since, nothing goes and it is asked anew.
 *
 * ⚠ Nothing is held in the browser. The source is invented, but the server reads it as it reads PI: through ODBC, from a view
 * (`tools/e2e/event-source.sql`, in the temporary database of the stand), and between two synchronizations the test takes events out of it. What that
 * doesn't cover is PI's own SQL, the bounds of the time in it, and its driver.
 *
 * The document, the connection, the map and the view are the test's own, `{run}` in every name, and are taken away at the end.
 * Run: workflow `e2e-stand` with `grep=sourceEventRemovalLive`. ⛔ Without a stand the file FAILS, it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

/** 11 of 14 is over the limit without a confirmation, which is ten. */
const Count = 14;
const upTo = (last: number, from = 1): number[] => Array.from({ length: last - from + 1 }, (_, index) => from + index);

interface Source {
  readonly name: string;
  /** What the source has no more; everything else is there again. */
  readonly without: (gone: readonly number[]) => void;
  /** ECR forgets the events it has read from here. */
  readonly forget: () => void;
  readonly drop: () => void;
  readonly signIn: { readonly authMode: 'UserPassword'; readonly userName: string; readonly password: string } | { readonly authMode: 'Windows' };
  readonly endpoint: string;
}

function eventSource(name: string, from: Date, to: Date): Source {
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');
  const password = `${randomBytes(18).toString('base64url')}-aA7`;
  const seconds = (at: Date): string => String(Math.floor(at.getTime() / 1000));
  const run = (step: 'create' | 'gone' | 'forget' | 'drop', gone: readonly number[] = []): void => {
    try {
      execFileSync('sqlcmd', [
        '-S', server, ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database,
        '-i', path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'event-source.sql'),
        '-v', `Step=${step}`, `Name=${name}`, `From=${seconds(from)}`, `To=${seconds(to)}`, `Count=${String(Count)}`, `Gone=x${gone.join('x')}x`,
        `SignIn=${login === '' ? '0' : '1'}`,
        // ⚠ The password goes by the environment, not by the command line (`sqlcmd` reads its variables from there too).
      ], { encoding: 'utf8', stdio: 'pipe', env: { ...process.env, SQLCMDSOURCEPASSWORD: password } });
    } catch (error) {
      const failure = error as { stdout?: string; stderr?: string };
      throw new Error(`event source, ${step}: ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
    }
  };
  run('create');

  return {
    name,
    without: (gone) => run('gone', gone),
    forget: () => run('forget'),
    drop: () => run('drop'),
    signIn: login === '' ? { authMode: 'Windows' } : { authMode: 'UserPassword', userName: name, password },
    endpoint: `Driver={ODBC Driver 18 for SQL Server};Server=${server};Database=${database};TrustServerCertificate=Yes${login === '' ? ';Trusted_Connection=Yes' : ''}`,
  };
}

interface Scene {
  readonly page: Page;
  readonly source: Source;
  /** Numbers of the events whose rows are in the document now; any other row there fails. */
  readonly rows: () => Promise<number[]>;
}

/** A document with a row for every event of the source, written by a synchronization, and the page of the connection. */
async function scene(browser: Browser, tag: string, check: (scene: Scene) => Promise<void>): Promise<void> {
  const page = await signedInAsAdmin(browser);
  const api = page.request;
  const world = new OwnWorld(browser, api, tag);
  const name = `E2E${tag}${world.run}`;
  const undo: (() => Promise<unknown>)[] = [() => world.remove()];
  try {
    const { versionId, base } = await world.template();
    await ok(await api.put(`${base}/sheets/PLANT`, { data: { nameL10n: { en: 'Plant' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
    const table = await ok<{ id: number }>(await api.put(`${base}/sheets/PLANT/tables/EVENTS`, {
      data: { nameL10n: { en: 'Plant events' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 },
    }), 'table');
    for (const [ordinal, [code, dataType]] of ([['STARTED', 'Date'], ['ENDED', 'Date'], ['VOL', 'Decimal']] as const).entries()) {
      await ok(await api.put(`${base}/tables/${String(table.id)}/columns/${code}`, {
        data: {
          headerL10n: { en: code }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false,
          precision: dataType === 'Decimal' ? 18 : null, scale: dataType === 'Decimal' ? 2 : null, defaultValue: null, displayFormat: null,
          lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
        },
      }), `column ${code}`);
    }
    await world.publish(base);
    const { documentId, periodKey } = await world.document(versionId);
    const structure = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(await api.get(`${base}/structure`), 'structure');
    const columns = structure.sheets[0]?.tables[0]?.columns ?? [];

    // In the open month and over by now: the synchronization writes a row only for an event that has ended.
    const [year, month] = [Math.floor(periodKey / 100), periodKey % 100];
    const source = eventSource(name, new Date(Date.UTC(year, month - 1, 1)), new Date(Math.min(Date.now() - 60_000, Date.UTC(year, month, 1))));
    undo.push(() => Promise.resolve(source.drop()));
    const connection = await ok<{ id: number }>(await api.post('/api/v1/data-sources', {
      data: { code: name, nameL10n: { en: `E2E events ${world.run}` }, transport: 'PiSqlClient', endpoint: source.endpoint, maxParallel: 1, ...source.signIn },
    }), 'connection');
    undo.push(() => removeDataSource(api, connection.id));
    const entity = await ok<{ id: number }>(await api.post('/api/v1/sources', {
      data: { dataSourceId: connection.id, code: name, displayName: null, entityPath: null, sourceKind: 'External', kind: 'TemplateView' },
    }), 'entity');
    const field = (code: string, sourceAttribute: string): Record<string, unknown> => ({
      targetColumnDefId: columns.find((column) => column.code === code)?.id, sourceAttribute, attributeScope: 'Event', valueKind: 'Direct',
    });
    const map = await ok<{ id: number }>(await api.post('/api/v1/source-event-maps', {
      data: {
        sourceEntityId: entity.id, documentId, tableDefId: table.id, volumeMode: 'None',
        fields: [field('STARTED', '$start'), field('ENDED', '$end'), field('VOL', 'VOLUME')],
      },
    }), 'event map');
    undo.push(async () => {
      source.forget();
      await ok(await api.delete(`/api/v1/source-event-maps/${String(map.id)}`), 'end of the event map');
    });

    const tables = await ok<{ tableInstanceId: number }[]>(await api.get(`/api/v1/documents/${String(documentId)}/tables?periodKey=${String(periodKey)}`), 'tables');
    const slice = `/api/v1/documents/${String(documentId)}/tables/${String(tables[0]?.tableInstanceId)}?periodKey=${String(periodKey)}`;
    const keysNow = async (): Promise<string[]> => (await ok<{ rows: { rowKey: string }[] }>(await api.get(slice), 'rows')).rows.map((row) => row.rowKey);

    await page.goto(`/admin/sources?panel=${name}&tab=events`);
    await synchronize(page);
    await expect.poll(async () => (await keysNow()).length, { message: 'a row for every event', timeout: 90_000 }).toBe(Count);
    const { items } = await ok<{ items: { sourceEventId: string; rowKey: string | null }[] }>(
      await api.get(`/api/v1/sources/${String(entity.id)}/source-events?limit=100`), 'events');
    const numberOf = new Map(items.map((item) => [item.rowKey ?? '', Number(item.sourceEventId.split('-').at(-1))]));

    await check({
      page, source,
      rows: async () => (await keysNow()).map((key) => numberOf.get(key) ?? Number.NaN).sort((a, b) => a - b),
    });
  } finally {
    // The last one made goes first; one that fails doesn't keep the others.
    for (const step of undo.reverse()) await step().catch((error: unknown) => expect.soft(String(error), 'cleanup').toBe(''));
    await page.context().close();
  }
}

const blocked = (page: Page): Locator => page.getByTestId('source-events-removal-blocked');

/** "Fetch now", and the end of its job. */
async function synchronize(page: Page): Promise<void> {
  const asked = page.waitForResponse((response) => response.request().method() === 'POST' && response.url().endsWith('/source-events/sync'));
  await page.locator('[data-source-events-sync]').click({ timeout: 60_000 });
  await finished(page.request, ((await (await asked).json()) as { jobId: string }).jobId);
}

async function finished(api: APIRequestContext, jobId: string): Promise<void> {
  let last = '';
  await expect.poll(async () => {
    last = await (await api.get(`/api/v1/jobs/${encodeURIComponent(jobId)}`)).text();
    return (JSON.parse(last) as { state?: string }).state;
  }, { message: 'the synchronization has ended', timeout: 90_000 }).toMatch(/Succeeded|Failed/);
  expect((JSON.parse(last) as { state?: string }).state, last.slice(0, 1500)).toBe('Succeeded');
}

/** The banner's button, the question, "Remove missing events", and the end of the job. */
async function confirm(page: Page, count: number): Promise<void> {
  await blocked(page).getByRole('button', { name: `Confirm removal (${String(count)})` }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText(`Remove ${String(count)} event rows missing from PI?`);
  const asked = page.waitForResponse((response) => response.request().method() === 'POST' && response.url().endsWith('/source-events/sync'));
  await dialog.getByRole('button', { name: 'Remove missing events' }).click();
  await finished(page.request, ((await (await asked).json()) as { jobId: string }).jobId);
}

test('sourceEventRemovalLive: more than the limit is told, confirmed, and exactly those rows go', async ({ browser }) => {
  await scene(browser, 'EvGone', async ({ page, source, rows }) => {
    await expect(blocked(page)).toHaveCount(0);
    source.without(upTo(11));
    await synchronize(page);
    await expect(blocked(page)).toContainText('11 events are missing from PI (limit without confirmation: 10; linked rows in the window: 14). Nothing was removed.', { timeout: 30_000 });
    await expect(blocked(page), 'nothing was confirmed before').not.toContainText('have changed');
    expect(await rows(), 'nothing goes without a person').toEqual(upTo(Count));

    await confirm(page, 11);
    await expect(blocked(page), 'the question is answered').toHaveCount(0, { timeout: 30_000 });
    expect(await rows(), 'exactly the rows of the missing events').toEqual([12, 13, 14]);
    await expect(page.locator('[data-source-events-total]')).toHaveAttribute('data-source-events-total', '3', { timeout: 30_000 });
  });
});

test('sourceEventRemovalLive: a source that has changed since the banner is asked about anew, and nothing goes', async ({ browser }) => {
  await scene(browser, 'EvAnew', async ({ page, source, rows }) => {
    source.without(upTo(11));
    await synchronize(page);
    await expect(blocked(page)).toContainText('11 events are missing from PI', { timeout: 30_000 });

    // As many as before, but others: the first one is there again, the twelfth is gone.
    source.without(upTo(12, 2));
    await confirm(page, 11);
    await expect(blocked(page)).toContainText('The events have changed since the removal was confirmed, so it has to be confirmed again.', { timeout: 30_000 });
    await expect(blocked(page)).toContainText('11 events are missing from PI');
    expect(await rows(), 'the confirmation was for other rows').toEqual(upTo(Count));

    await confirm(page, 11);
    await expect(blocked(page)).toHaveCount(0, { timeout: 30_000 });
    expect(await rows()).toEqual([1, 13, 14]);
  });
});
