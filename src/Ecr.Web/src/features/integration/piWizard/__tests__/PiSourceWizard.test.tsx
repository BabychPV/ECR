import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { renderWithQuery } from '@/test/render';
import { PiSourceWizard } from '../PiSourceWizard';

/**
 * Майстер «Add PI data» (integ-pi-wizard-6, макет 11.12, екрани 2–5) — AC-0 людини: Flert_real → вʼюха
 * FlareEventFull_Manual_V → ID=Key, StartTime=Start, Modified=ChangedAt → куди писати → розклад → «Create».
 */

const Root = [
  { code: 'FlareDailyReport_V', displayName: null, path: null, kind: 'TemplateView', dataType: null, unitSymbol: null },
  { code: 'FlareEventFull_Manual_V', displayName: null, path: null, kind: 'TemplateView', dataType: null, unitSymbol: null },
  { code: 'FlareEventFull_Manual', displayName: null, path: null, kind: 'EventTemplate', dataType: null, unitSymbol: null },
  { code: 'Equipment', displayName: null, path: '?template=Equipment', kind: 'ElementTemplate', dataType: null, unitSymbol: null },
];

const Columns = [
  { name: 'ID', dataType: 'Guid', nullable: false, ordinal: 1, isParameter: false, suggestedRole: 'Key' },
  { name: 'Modified', dataType: 'DateTime', nullable: false, ordinal: 2, isParameter: false, suggestedRole: 'ChangedAt' },
  { name: 'StartTime', dataType: 'DateTime', nullable: false, ordinal: 3, isParameter: false, suggestedRole: 'Start' },
  { name: 'EndTime', dataType: 'DateTime', nullable: true, ordinal: 4, isParameter: false, suggestedRole: 'End' },
  { name: 'Name', dataType: 'String', nullable: true, ordinal: 5, isParameter: false, suggestedRole: null },
  { name: 'Volume', dataType: 'Double', nullable: true, ordinal: 6, isParameter: false, suggestedRole: null },
];

const Preview = {
  columns: Columns.map((c) => ({ name: c.name, dataType: c.dataType, suggestedRole: c.suggestedRole })),
  rows: [
    ['f1d4de7c-0001', '2026-12-11T15:54:00Z', '2023-01-02T00:28:15Z', '2023-01-02T00:34:05Z', 'FlareEventFull_Manual_2023-01-02', 12.84],
    ['f1d4de7a-0002', '2026-12-11T15:54:00Z', '2023-01-02T00:17:20Z', '2023-01-02T01:39:30Z', 'FlareEventFull_Manual_2023-01-02b', 3.1],
  ],
  elapsedMs: 333,
  truncated: true,
};

const Registries = [
  {
    id: 5,
    code: 'Flares',
    nameL10n: { en: 'Flares' },
    fields: [
      { id: 51, code: 'Volume', dataType: 'Decimal', nameL10n: { en: 'Volume' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null },
      { id: 52, code: 'Started', dataType: 'DateTime', nameL10n: { en: 'Started' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null },
    ],
    isHierarchical: false,
    isTemporal: false,
    sourceKind: 'External',
  },
];

const DryRun = {
  sourceEntityId: 77,
  elapsedMs: 512,
  maxEventsPerMonth: 5000,
  timeZoneId: 'Asia/Almaty',
  months: [
    { month: '2026-11', events: 14, truncated: false, sums: [{ columnName: 'Volume', ecrName: 'Volume', count: 14, sum: '182.4' }], unmatched: [] },
  ],
};

interface Call {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

let calls: Call[] = [];
/** Права сесії; типово — усі потрібні майстру (SRC-4: прив'язка потоку — `Calculation.ManageSourceBinding`). */
let Permissions: string[] = ['Integration.Manage', 'Calculation.ManageSourceBinding'];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function stub(): void {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const method = init?.method ?? 'GET';
      calls.push({ method, path: url.pathname, body: init?.body === undefined ? null : JSON.parse(String(init.body)) });
      const p = url.pathname;
      if (p === '/api/v1/me') {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: Permissions, simulatedForUserId: null, userId: 1, userName: 't' });
      }
      if (p.endsWith('/catalog')) return json({ items: Root, nextCursor: null });
      if (p.endsWith('/objects/columns')) return json(Columns);
      if (p.endsWith('/objects/preview')) return json(Preview);
      if (p === '/api/v1/calc-subjects') return json({ canApprove: true, canRun: true, items: [] });
      if (p === '/api/v1/registries') return json(Registries);
      if (p === '/api/v1/sources' && method === 'POST') return json({ id: 77, code: 'FlareEventFull_Manual_V' }, 201);
      if (p === '/api/v1/sources/77/dry-run') return json(DryRun);
      return json({});
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  Permissions = ['Integration.Manage', 'Calculation.ManageSourceBinding'];
});

async function pickOption(label: RegExp | string, option: RegExp | string): Promise<void> {
  const input = await screen.findByLabelText(label);
  // ⚠ Поле вимкнене, доки перелік вантажиться: клац по ньому список не відкриває.
  await waitFor(() => expect(input).toHaveProperty('disabled', false));
  fireEvent.click(input);
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

/** Елемент за селектором — коли з'явиться (`waitFor` з `null` завершився б одразу). */
async function found(selector: string): Promise<HTMLElement> {
  return waitFor(() => {
    const node = document.querySelector<HTMLElement>(selector);
    if (node === null) throw new Error(`немає ${selector}`);
    return node;
  });
}

function next(): HTMLElement {
  return document.querySelector<HTMLElement>('[data-wizard-next]') as HTMLElement;
}

/** Підмінити окремі відповіді поверх `stub()`: `null` — віддати базовій заглушці. */
function override(handler: (path: string, method: string) => Response | null): void {
  const base = globalThis.fetch;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const method = init?.method ?? 'GET';
      const answer = handler(url.pathname, method);
      if (answer === null) return base(input, init);
      calls.push({ method, path: url.pathname, body: init?.body === undefined ? null : JSON.parse(String(init.body)) });
      return answer;
    }),
  );
}

/** Кроки 1–3 до розкладу; `destination` — що зробити на кроці 3. */
async function toSchedule(destination: () => Promise<void>): Promise<void> {
  fireEvent.click(await found('[data-wizard-item="FlareEventFull_Manual_V"]'));
  await waitFor(() => expect(next()).toHaveProperty('disabled', false));
  fireEvent.click(next());
  await waitFor(() => expect(document.querySelector('[data-wizard-chosen-count="4"]')).not.toBeNull());
  fireEvent.click(next());
  await destination();
  await waitFor(() => expect(next()).toHaveProperty('disabled', false));
  fireEvent.click(next());
  await found('[data-wizard-schedule]');
}

function writesOf(): string[] {
  return calls
    .filter((call) => call.method !== 'GET' && !call.path.endsWith('/objects/preview'))
    .map((call) => `${call.method} ${call.path}`);
}

describe('PI wizard — AC-0 людини', () => {
  it('вʼюха → ролі з підказки → довідник → розклад → сутність, колонки, прив\'язка, мапінг, розклад', async () => {
    stub();
    const onCreated = vi.fn();
    renderWithQuery(
      <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} onCreated={onCreated} />,
    );

    // Крок 1: вʼюхи RTQP — спосіб за замовчуванням; шаблони — в іншому перемикачі.
    const item = await waitFor(() => {
      const found = document.querySelector<HTMLElement>('[data-wizard-item="FlareEventFull_Manual_V"]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(document.querySelector('[data-wizard-item="FlareEventFull_Manual"]')).toBeNull();
    expect(next()).toHaveProperty('disabled', true);
    fireEvent.click(item);

    // 5 рядків з PI праворуч.
    const preview = await waitFor(() => {
      const table = document.querySelector<HTMLElement>('[data-wizard-preview="source"]');
      expect(table).not.toBeNull();
      return table as HTMLElement;
    });
    expect(within(preview).getByText('f1d4de7c-0001')).toBeTruthy();
    expect(document.querySelector('[data-wizard-used="no"]')).not.toBeNull();

    // Крок 2: ролі підказано сервером; Value — галочкою.
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-columns-table]')).not.toBeNull());
    expect(document.querySelector('[data-wizard-chosen-count="4"]')).not.toBeNull();
    expect(document.querySelector('[data-wizard-problems]')).toBeNull();
    const volume = document.querySelector<HTMLElement>('[data-wizard-column="Volume"]') as HTMLElement;
    fireEvent.click(within(volume).getByRole('checkbox'));
    await waitFor(() => expect(document.querySelector('[data-wizard-chosen-count="5"]')).not.toBeNull());

    // Без ключа далі не можна — проблему видно до «Create».
    const id = document.querySelector<HTMLElement>('[data-wizard-column="ID"]') as HTMLElement;
    fireEvent.click(within(id).getByRole('checkbox'));
    await waitFor(() => expect(document.querySelector('[data-wizard-problems]')).not.toBeNull());
    expect(next()).toHaveProperty('disabled', true);
    fireEvent.click(within(id).getByRole('checkbox'));
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));

    // Крок 3: A — за замовчуванням; потоку немає, тож — довідник.
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-destination="Calc"]')).not.toBeNull());
    fireEvent.click(document.querySelector<HTMLElement>('[data-wizard-dest-card="Registry"]') as HTMLElement);
    await pickOption(/piWizard\.registry(?![A-Za-z])/, 'Flares');
    await pickOption(/piWizard\.fieldFor \(column=Volume\)/, /^Volume/);
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));

    // Крок 4: щогодини з 01.01 поточного року; «Create».
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-schedule]')).not.toBeNull());
    fireEvent.click(next());

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(77));
    const writes = calls.filter((call) => call.method !== 'GET' && !call.path.endsWith('/objects/preview'));
    expect(writes.map((call) => `${call.method} ${call.path}`)).toEqual([
      'POST /api/v1/sources',
      'PUT /api/v1/sources/77/columns',
      'PUT /api/v1/sources/77/registry',
      'POST /api/v1/entity-field-maps',
      'POST /api/v1/collection-schedules',
    ]);
    expect(writes[0]?.body).toMatchObject({ dataSourceId: 3, code: 'FlareEventFull_Manual_V', kind: 'TemplateView', entityPath: null });
    expect(writes[1]?.body).toEqual({
      readMethod: 'View',
      sql: null,
      columns: [
        { columnName: 'ID', role: 'Key', ecrName: 'ID', dataType: 'Guid' },
        { columnName: 'Modified', role: 'ChangedAt', ecrName: 'Modified', dataType: 'DateTime' },
        { columnName: 'StartTime', role: 'Start', ecrName: 'StartTime', dataType: 'DateTime' },
        { columnName: 'EndTime', role: 'End', ecrName: 'EndTime', dataType: 'DateTime' },
        { columnName: 'Volume', role: 'Value', ecrName: 'Volume', dataType: 'Double' },
      ],
    });
    expect(writes[2]?.body).toEqual({ registryDefId: 5 });
    expect(writes[3]?.body).toMatchObject({ sourceEntityId: 77, sourceField: 'Volume', targetKind: 'RegistryField', targetRegistryFieldDefId: 51 });
    expect(writes[4]?.body).toMatchObject({ sourceEntityId: 77, cron: '0 0 * * * ?', isEnabled: true });
  });

  it('відмова посередині: повтор продовжує з того ж кроку, сутність не заводиться вдруге', async () => {
    stub();
    let failColumns = true;
    const base = globalThis.fetch;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input), 'http://localhost');
        if (url.pathname.endsWith('/columns') && init?.method === 'PUT' && failColumns) {
          failColumns = false;
          calls.push({ method: 'PUT', path: url.pathname, body: null });
          return json({ status: 422, errorCode: 'ECR-REQ-0422', messageKey: 'err.ECR-REQ-0422.sourceColumnsKey' }, 422);
        }
        return base(input, init);
      }),
    );
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} />);
    fireEvent.click(
      await found('[data-wizard-item="FlareEventFull_Manual_V"]'),
    );
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-chosen-count="4"]')).not.toBeNull());
    fireEvent.click(next());
    fireEvent.click(document.querySelector<HTMLElement>('[data-wizard-dest-card="Registry"]') as HTMLElement);
    await pickOption(/piWizard\.registry(?![A-Za-z])/, 'Flares');
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-schedule]')).not.toBeNull());
    fireEvent.click(next());
    await waitFor(() => expect(calls.filter((call) => call.path.endsWith('/77/columns'))).toHaveLength(1));
    await waitFor(() => expect(next().hasAttribute('data-loading')).toBe(false));

    fireEvent.click(next());
    await waitFor(() => expect(calls.filter((call) => call.path.endsWith('/77/columns'))).toHaveLength(2));
    expect(calls.filter((call) => call.method === 'POST' && call.path === '/api/v1/sources')).toHaveLength(1);
  });

  it('зі сторінки потоку (варіант A): пробне читання заводить сутність, «Create» лише додає вхід потоку і розклад', async () => {
    stub();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} presetStream={9} onClose={() => undefined} />);
    fireEvent.click(
      await found('[data-wizard-item="FlareEventFull_Manual_V"]'),
    );
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-chosen-count="4"]')).not.toBeNull());
    fireEvent.click(next());
    // Зі сторінки потоку: A з потоком, B і C недоступні.
    expect(document.querySelector('[data-wizard-dest-card="Registry"]')).toHaveProperty('disabled', true);
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-schedule]')).not.toBeNull());

    // Пробне читання: сутність і колонки — один раз; далі `dry-run` за місяцями.
    fireEvent.click(await found('[data-wizard-test-read-run]'));
    await found('[data-wizard-test-read-month="2026-11"]');
    const dryRun = calls.find((call) => call.path === '/api/v1/sources/77/dry-run');
    expect(dryRun?.method).toBe('POST');
    expect(dryRun?.body).toMatchObject({ toMonth: expect.stringMatching(/^\d{4}-\d{2}$/) as unknown });

    // «Create» не заводить сутність удруге: вхід потоку 9 і розклад.
    expect(next()).toHaveProperty('disabled', false);
    fireEvent.click(next());
    await waitFor(() => expect(calls.some((call) => call.path === '/api/v1/collection-schedules')).toBe(true));
    // Попередній перегляд — теж POST, але це читання PI, не запис.
    const writes = calls
      .filter((call) => call.method !== 'GET' && !call.path.endsWith('/objects/preview'))
      .map((call) => `${call.method} ${call.path}`);
    expect(writes).toEqual([
      'POST /api/v1/sources',
      'PUT /api/v1/sources/77/columns',
      'POST /api/v1/sources/77/dry-run',
      'POST /api/v1/calc-subjects/9/inputs',
      'POST /api/v1/collection-schedules',
    ]);
    expect(calls.find((call) => call.path === '/api/v1/calc-subjects/9/inputs')?.body).toEqual({ sourceEntityId: 77 });
  });

  it('без Calculation.ManageSourceBinding: варіант A недоступний з поясненням, типово — довідник', async () => {
    Permissions = ['Integration.Manage'];
    stub();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} />);
    fireEvent.click(await found('[data-wizard-item="FlareEventFull_Manual_V"]'));
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await waitFor(() => expect(document.querySelector('[data-wizard-chosen-count="4"]')).not.toBeNull());
    fireEvent.click(next());
    await found('[data-wizard-destination="Registry"]');
    expect(document.querySelector('[data-wizard-dest-card="Calc"]')).toHaveProperty('disabled', true);
    expect(document.querySelector('[data-wizard-dest-no-right]')).not.toBeNull();
  });

  it('довідник: відмова другого мапінгу — повтор доробляє лише його, прив\'язку й перший мапінг не повторює', async () => {
    stub();
    let failSecond = true;
    let maps = 0;
    override((path, method) => {
      if (path !== '/api/v1/entity-field-maps' || method !== 'POST') return null;
      maps += 1;
      if (maps === 2 && failSecond) {
        failSecond = false;
        return json({ status: 500, errorCode: 'ECR-SYS-0500', title: 'boom' }, 500);
      }
      return json({ id: maps }, 201);
    });
    const onCreated = vi.fn();
    renderWithQuery(
      <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} onCreated={onCreated} />,
    );
    await toSchedule(async () => {
      fireEvent.click(await found('[data-wizard-dest-card="Registry"]'));
      await pickOption(/piWizard\.registry(?![A-Za-z])/, 'Flares');
      await pickOption(/piWizard\.fieldFor \(column=StartTime\)/, /^Started/);
      await pickOption(/piWizard\.fieldFor \(column=EndTime\)/, /^Volume/);
    });

    fireEvent.click(next());
    await waitFor(() => expect(maps).toBe(2));
    await waitFor(() => expect(next().hasAttribute('data-loading')).toBe(false));
    expect(onCreated).not.toHaveBeenCalled();

    fireEvent.click(next());
    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(77));
    expect(writesOf()).toEqual([
      'POST /api/v1/sources',
      'PUT /api/v1/sources/77/columns',
      'PUT /api/v1/sources/77/registry',
      'POST /api/v1/entity-field-maps',
      'POST /api/v1/entity-field-maps',
      'POST /api/v1/entity-field-maps',
      'POST /api/v1/collection-schedules',
    ]);
    const mapped = calls.filter((call) => call.path === '/api/v1/entity-field-maps').map((call) => (call.body as { sourceField: string }).sourceField);
    expect(mapped).toEqual(['StartTime', 'EndTime', 'EndTime']);
  });

  it('пробне читання і «Create» не йдуть разом: поки читання триває, «Create» вимкнено, сутність — одна', async () => {
    stub();
    let release: (() => void) | null = null;
    const base = globalThis.fetch;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input), 'http://localhost');
        if (url.pathname === '/api/v1/sources/77/dry-run') {
          await new Promise<void>((resolve) => {
            release = resolve;
          });
        }
        return base(input, init);
      }),
    );
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} presetStream={9} onClose={() => undefined} />);
    await toSchedule(async () => {
      await found('[data-wizard-destination="Calc"]');
    });

    fireEvent.click(await found('[data-wizard-test-read-run]'));
    await waitFor(() => expect(release).not.toBeNull());
    await waitFor(() => expect(next()).toHaveProperty('disabled', true));
    fireEvent.click(next());
    expect(calls.filter((call) => call.method === 'POST' && call.path === '/api/v1/sources')).toHaveLength(1);

    (release as unknown as () => void)();
    await found('[data-wizard-test-read-month="2026-11"]');
    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await waitFor(() => expect(calls.some((call) => call.path === '/api/v1/collection-schedules')).toBe(true));
    expect(calls.filter((call) => call.method === 'POST' && call.path === '/api/v1/sources')).toHaveLength(1);
  });

  it('сутність уже є (409 sourceEntityDuplicate): зрозуміле пояснення й посилання на неї', async () => {
    stub();
    override((path, method) =>
      path === '/api/v1/sources' && method === 'POST'
        ? json({ status: 409, errorCode: 'ECR-INT-0409', messageKey: 'err.ECR-INT-0409.sourceEntityDuplicate' }, 409)
        : null,
    );
    const existing = [{ id: 41, code: 'FlareEventFull_Manual_V', dataSourceId: 3 }] as unknown as SourceEntityStatus[];
    renderWithQuery(
      <MemoryRouter>
        <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={existing} presetStream={9} onClose={() => undefined} />
      </MemoryRouter>,
    );
    await toSchedule(async () => {
      await found('[data-wizard-destination="Calc"]');
    });
    fireEvent.click(next());

    const link = await found('[data-wizard-entity-exists-link]');
    expect(link.getAttribute('href')).toBe('/admin/sources?entity=41');
    expect(document.querySelector('[data-wizard-entity-exists]')?.textContent).toContain('piWizard.entityExistsHint');
  });

  // fx-live-1214-texts AC-3: покинутий майстер лишає сутність без розкладу, мапінгів і прив'язки — наступний запуск її
  // усиновлює (409 → та сама сутність), а не впирається в «already collected». Сутність у користуванні — як і досі банер.
  describe('409 sourceEntityDuplicate: усиновлення покинутої сутності', () => {
    function duplicateWith(options: { registryDefId?: number | null; schedules?: unknown; mappedFields?: unknown[] }): void {
      stub();
      override((path, method) => {
        if (path === '/api/v1/sources' && method === 'POST') {
          return json({ status: 409, errorCode: 'ECR-INT-0409', messageKey: 'err.ECR-INT-0409.sourceEntityDuplicate' }, 409);
        }
        if (path === '/api/v1/collection-schedules' && method === 'GET') return json(options.schedules ?? []);
        if (path === '/api/v1/sources/41/mapping/preview') return json({ fields: options.mappedFields ?? [] });
        return null;
      });
      const existing = [
        { id: 41, code: 'FlareEventFull_Manual_V', dataSourceId: 3, dataSourceCode: 'Flert_real', registryDefId: options.registryDefId ?? null },
      ] as unknown as SourceEntityStatus[];
      renderWithQuery(
        <MemoryRouter>
          <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={existing} presetStream={9} onClose={() => undefined} />
        </MemoryRouter>,
      );
    }

    it("без розкладу, мапінгів і прив'язки — сутність усиновлено: банера немає, далі працюємо з нею", async () => {
      duplicateWith({});
      await toSchedule(async () => {
        await found('[data-wizard-destination="Calc"]');
      });
      fireEvent.click(next());

      await waitFor(() => expect(calls.some((call) => call.path.startsWith('/api/v1/sources/41/'))).toBe(true));
      expect(document.querySelector('[data-wizard-entity-exists]')).toBeNull();
    });

    it.each([
      ['є розклад', { schedules: [{ id: 1, sourceEntityId: 41 }] }],
      ['є мапінг', { mappedFields: [{ fieldMapId: 5 }] }],
      ["є прив'язка довідника", { registryDefId: 5 }],
    ])('%s — сутність у користуванні, лишається банер', async (_name, options) => {
      duplicateWith(options);
      await toSchedule(async () => {
        await found('[data-wizard-destination="Calc"]');
      });
      fireEvent.click(next());

      await found('[data-wizard-entity-exists]');
    });
  });

  it('закриття після заведеної сутності: питає й каже, що сутність лишається', async () => {
    stub();
    const onClose = vi.fn();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} presetStream={9} onClose={onClose} />);
    await toSchedule(async () => {
      await found('[data-wizard-destination="Calc"]');
    });
    fireEvent.click(await found('[data-wizard-test-read-run]'));
    await found('[data-wizard-test-read-month="2026-11"]');

    fireEvent.keyDown(document.querySelector('[data-pi-wizard]') as HTMLElement, { key: 'Escape' });
    const confirm = await found('[data-wizard-close-leave]');
    expect(screen.getByText(/piWizard\.closeEntityStays/)).toBeTruthy();
    expect(onClose).not.toHaveBeenCalled();
    fireEvent.click(confirm);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('закриття після пробного читання оновлює перелік сутностей (сутність видно на «Sources»)', async () => {
    stub();
    const invalidate = vi.spyOn(QueryClient.prototype, 'invalidateQueries');
    const onClose = vi.fn();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} presetStream={9} onClose={onClose} />);
    await toSchedule(async () => {
      await found('[data-wizard-destination="Calc"]');
    });
    fireEvent.click(await found('[data-wizard-test-read-run]'));
    await found('[data-wizard-test-read-month="2026-11"]');
    invalidate.mockClear();

    fireEvent.keyDown(document.querySelector('[data-pi-wizard]') as HTMLElement, { key: 'Escape' });
    fireEvent.click(await found('[data-wizard-close-leave]'));
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(invalidate.mock.calls.some(([filters]) => JSON.stringify(filters?.queryKey) === '["sources"]')).toBe(true);
    invalidate.mockRestore();
  });

  it('пробне читання типово — один місяць (останній закритий), а не весь рік; увесь діапазон — лише за вибором', async () => {
    stub();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} presetStream={9} onClose={() => undefined} />);
    await toSchedule(async () => {
      await found('[data-wizard-destination="Calc"]');
    });
    expect(document.querySelector('[data-wizard-test-read-month-picker]')).not.toBeNull();
    fireEvent.click(await found('[data-wizard-test-read-run]'));
    await found('[data-wizard-test-read-month="2026-11"]');
    const body = calls.find((call) => call.path === '/api/v1/sources/77/dry-run')?.body as { fromMonth: string; toMonth: string };
    expect(body.fromMonth).toBe(body.toMonth);
  });
});
