import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { expect, type Locator, type Page, type Route } from '@playwright/test';

/**
 * A table of made-up data in the REAL `DocumentGrid` and a real browser: the DEV route shows the grid, the server is answered here
 * (`page.route`), the texts are the seeds of the product. No stand and no database are needed.
 */
export const WorldDocument = 9_001;
export const WorldTable = 9_001;
export const WorldPeriod = 202_609;

export interface WorldColumn {
  readonly code: string;
  readonly header: string;
  readonly dataType: string;
  readonly [field: string]: unknown;
}

export interface WorldEntry {
  readonly id: number;
  readonly code: string;
  readonly display: string;
  readonly [field: string]: unknown;
}

export interface World {
  readonly columns: readonly WorldColumn[];
  readonly rows: readonly { readonly label?: string | null; readonly cells: Readonly<Record<string, unknown>> }[];
  readonly registries?: Readonly<Record<string, { readonly id: number; readonly entries: readonly WorldEntry[] }>>;
  readonly headerGroups?: readonly { readonly id: number; readonly code: string; readonly parentId: number | null; readonly ordinal: number; readonly label: string }[];
  /** A long table: read by pages of this many rows; the rows of the next pages come after `pageDelayMs`. */
  readonly pageRows?: number;
  readonly pageDelayMs?: number;
}

/** The texts of a language as the seeds of the product give them. */
export function seedTexts(language: 'en' | 'ru' | 'kz'): Record<string, string> {
  const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../Ecr.Infrastructure/Persistence/Sql/seed');
  const features = path.join(root, 'features');
  const files = [path.join(root, '00-prelude.sql'), ...readdirSync(features).sort().map((name) => path.join(features, name))];
  const texts: Record<string, string> = {};
  const value = "N'((?:[^']|'')*)'";
  const plain = (text: string): string => text.replace(/''/g, "'");
  for (const file of files) {
    for (const batch of readFileSync(file, 'utf8').split(/^\s*GO\s*$/m)) {
      const changed = /INSERT INTO #UiChanged/.test(batch);
      if (/INSERT INTO #UiRemoved/.test(batch)) continue;
      const row = new RegExp(`\\(\\s*${value}\\s*,\\s*N'${language}'\\s*,\\s*${value}${changed ? `\\s*,\\s*${value}` : ''}`, 'g');
      for (const found of batch.matchAll(row)) texts[plain(found[1] ?? '')] = plain((changed ? found[3] : found[2]) ?? '');
    }
  }

  return texts;
}

const fullColumn = (column: WorldColumn, ordinal: number): Record<string, unknown> => ({
  defaultValue: null, displayFormat: null, headerGroupId: null, id: ordinal + 1, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
  lookupRegistryDefId: null, ordinal, unitId: null, unitSymbol: null, ...column,
});

/** What the page sent to be saved: `[row, column, value]`. */
export type Sent = [string, string, unknown][];

export type Language = 'en' | 'ru' | 'kz';

/** Answers of a page around the grid, asked first; `undefined` - the grid's own answer. */
export type Answers = (at: string, url: URL, method: string) => unknown;

/** The server of a made-up table, in the browser. */
export async function serveWorld(page: Page, world: World, language: Language, answers: Answers = () => undefined): Promise<Sent> {
  const sent: Sent = [];
  const texts = seedTexts(language);
  const saved = new Map<string, Record<string, unknown>>();
  const shape = {
    cellConfirmations: {}, cellPermissions: {}, cellStyles: {}, headerGroups: world.headerGroups ?? [], periodKey: WorldPeriod, tableInstanceId: WorldTable,
  };
  const columns = world.columns.map(fullColumn);
  const compactRow = (index: number): Record<string, unknown> => {
    const row = world.rows[index];
    const key = `r${String(index + 1).padStart(5, '0')}`;
    const cells = { ...row?.cells, ...saved.get(key) };

    return { k: key, v: `v${String(index)}`, o: index, t: 'Item', l: row?.label ?? null, c: world.columns.flatMap((column, i) => (cells[column.code] === undefined ? [] : [i, cells[column.code]])) };
  };
  const compact = (from: number, count: number, withColumns = true): Record<string, unknown> => ({
    slice: { ...shape, columns: withColumns ? columns : [], rows: [] },
    cellColumns: world.columns.map((column) => column.code),
    rows: Array.from({ length: Math.max(0, Math.min(count, world.rows.length - from)) }, (_, i) => compactRow(from + i)),
  });
  const rowset = { totalRows: world.rows.length, rowsetToken: 'w1' };
  const later = (): Promise<void> => new Promise((resolve) => { setTimeout(resolve, world.pageDelayMs ?? 0); });

  await page.addInitScript(() => { (window as unknown as { __standFetchInstalled: boolean }).__standFetchInstalled = true; });
  await page.route(/\/api\/v1\//, async (route: Route) => {
    const request = route.request();
    const url = new URL(request.url());
    const at = url.pathname.replace(/^.*\/api\/v1/, '');
    const json = (body: unknown, status = 200): Promise<void> => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    const own = answers(at, url, request.method());
    if (own !== undefined) return json(own);
    if (at.startsWith('/ui-strings/')) return json({ language, revision: 1, strings: texts });
    if (at === '/me') return json({ userId: 1, userName: 'stand', language, permissions: ['Registry.View'], denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null });
    if (at.endsWith('/cells') && request.method() === 'PATCH') {
      for (const row of (request.postDataJSON() as { rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).rows) {
        for (const cell of row.cells) {
          sent.push([row.rowKey, cell.columnCode, cell.value]);
          saved.set(row.rowKey, { ...saved.get(row.rowKey), [cell.columnCode]: cell.value });
        }
      }

      return json({ appliedCells: 1, rowVersions: {}, validation: [] });
    }
    const table = /\/tables\/\d+(\/.*)?$/.exec(at)?.[1];
    if (table === '/compact') {
      if (world.pageRows === undefined) return json(compact(0, world.rows.length));

      return json({ ...compact(0, world.pageRows), ...rowset, hasRowLabels: world.rows.some((row) => (row.label ?? null) !== null), paging: { cellBudget: 0, minRows: 0, maxRows: 2_000, pageRows: world.pageRows } });
    }
    if (table === '/rows') {
      await later();
      const from = Number(url.searchParams.get('from'));

      return json({ from, page: compact(from, Number(url.searchParams.get('count')), false), ...rowset, rowsetChanged: false });
    }
    if (table === '/rows/lost-references') return json({ total: 0, positions: [], page: { from: null, page: compact(0, 0, false), ...rowset, rowsetChanged: false } });
    if (table === '/totals') return json({ columns: {}, watermark: 'AAAAAAAAAAk=', ...rowset });
    const registry = /^\/registries\/([^/]+)\/entries(\/\d+)?$/.exec(at);
    if (registry !== null) {
      const entries = world.registries?.[registry[1] ?? '']?.entries ?? [];
      if (registry[2] !== undefined) return json({}, 404);

      return json(entries.map((entry) => ({ parentEntryId: null, validFrom: null, validTo: null, ...entry })));
    }
    if (at === '/registries') return json(Object.entries(world.registries ?? {}).map(([code, { id }]) => ({ id, code, nameL10n: { values: { en: code } }, isTemporal: false })));
    if (/^\/me\/preferences\/./.test(at)) return json({});

    return json([]);
  });

  return sent;
}

/** The DEV route does not load the texts (the shell of the application does), so another one is opened first and the texts are loaded there. */
async function loadTexts(page: Page, language: Language, next: string): Promise<void> {
  await page.goto('/_key-commit-gate');
  await page.evaluate(async ([lang, to]) => {
    const i18n = (await import(/* @vite-ignore */ `${window.location.origin}/src/shared/i18n/index.ts`)) as { loadCatalog: (lang: string, scope: string) => Promise<void> };
    await i18n.loadCatalog(lang, 'private');
    window.history.pushState(null, '', to);
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, [language, next] as const);
}

/** A part of a screen (`scenes.tsx`) alone on the page. */
export async function openScene(page: Page, name: string, language: Language = 'en'): Promise<void> {
  await serveWorld(page, { columns: [], rows: [] }, language);
  await loadTexts(page, language, '/_key-commit-gate');
  await page.evaluate(async (scene) => {
    ((await import(/* @vite-ignore */ `${window.location.origin}/e2e/scenes.tsx`)) as { show: (name: string) => void }).show(scene);
  }, name);
}

export async function openWorld(page: Page, world: World, language: Language = 'en'): Promise<{ sent: Sent; grid: Locator }> {
  const sent = await serveWorld(page, world, language);
  await loadTexts(page, language, '/_key-commit-gate/document');
  await page.addStyleTag({ content: '[data-stand]{width:100% !important}' });
  const grid = page.locator('revo-grid').first();
  await expect(grid.locator('revogr-data[type="rgRow"] .rgCell').first()).toBeVisible({ timeout: 100_000 });

  return { sent, grid };
}

/** A cell by the grid's own numbers: the column in its section, the row. */
export const cellOf = (grid: Locator, column: number, row: number): Locator =>
  grid.locator(`revogr-viewport-scroll.rgCol revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(column)}"][data-rgrow="${String(row)}"]`);

export const clipboardText = (page: Page): Promise<string> => page.evaluate(() => navigator.clipboard.readText());
