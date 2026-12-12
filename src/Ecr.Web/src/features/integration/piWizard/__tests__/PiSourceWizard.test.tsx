import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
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
    fields: [{ id: 51, code: 'Volume', dataType: 'Decimal', nameL10n: { en: 'Volume' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null }],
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
});
