import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { PiSourceWizard } from '../PiSourceWizard';

/**
 * ✎ integ-pi-wizard-inline-create (людина 13.12: «хочу щоб в цьому вікні я все одразу зробив а не стрибати»). AC-0:
 * FlareDailyReport_V → потоку ще немає → «+ New stream» на кроці 3 → потік створено й вибрано, майстер не втратив стану.
 */

const Root = [{ code: 'FlareDailyReport_V', displayName: null, path: null, kind: 'TemplateView', dataType: null, unitSymbol: null }];

const Columns = [
  { name: 'ID', dataType: 'Guid', nullable: false, ordinal: 1, isParameter: false, suggestedRole: 'Key' },
  { name: 'Modified', dataType: 'DateTime', nullable: false, ordinal: 2, isParameter: false, suggestedRole: 'ChangedAt' },
  { name: 'StartTime', dataType: 'DateTime', nullable: false, ordinal: 3, isParameter: false, suggestedRole: 'Start' },
  { name: 'Volume', dataType: 'Double', nullable: true, ordinal: 4, isParameter: false, suggestedRole: 'Value' },
];

const Preview = {
  columns: Columns.map((c) => ({ name: c.name, dataType: c.dataType, suggestedRole: c.suggestedRole })),
  rows: [['f1-0001', '2026-12-11T15:54:00Z', '2026-12-01T00:28:15Z', 12.84]],
  elapsedMs: 120,
  truncated: false,
};

const Roles = {
  dataSourceId: 3,
  sourceEntityId: 77,
  eventIdColumn: 'ID',
  keyColumns: ['ID'],
  rangeColumn: 'StartTime',
  dateColumn: 'StartTime',
  modifiedColumn: 'Modified',
  query: null,
  viewColumns: [{ kind: 'Input', sourceName: 'Volume', columnName: 'Volume', dataType: 'Number', isVisible: true }],
};

const Subject = {
  id: 41,
  code: 'FlareDailyReport_V',
  name: 'FlareDailyReport_V',
  dataSourceCode: 'Flert_real',
  methodologyCode: 'FLARE',
};

interface Call {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
  readonly ifMatch: string | null;
}

let calls: Call[] = [];
let Permissions: string[] = [];
let streams: (typeof Subject)[] = [];
let registries: unknown[] = [];
/** Відповідь на `POST /calc-subjects/streams`; `null` — успіх. */
let streamRefusal: Response | null = null;

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function stub(): void {
  calls = [];
  streams = [];
  registries = [];
  streamRefusal = null;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const method = init?.method ?? 'GET';
      const headers = new Headers(init?.headers);
      calls.push({
        method,
        path: url.pathname,
        body: init?.body === undefined ? null : JSON.parse(String(init.body)),
        ifMatch: headers.get('If-Match'),
      });
      const p = url.pathname;
      if (p === '/api/v1/me') {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: Permissions, simulatedForUserId: null, userId: 1, userName: 't' });
      }
      if (p.endsWith('/catalog')) return json({ items: Root, nextCursor: null });
      if (p.endsWith('/objects/columns')) return json(Columns);
      if (p.endsWith('/objects/preview')) return json(Preview);
      if (p === '/api/v1/calc-subjects') return json({ canApprove: true, canRun: true, items: streams });
      if (p === '/api/v1/methodologies') return json([{ id: 9, code: 'FLARE', group: null, nameL10n: { en: 'Flaring' }, versions: [] }]);
      if (p === '/api/v1/sources' && method === 'POST') return json({ id: 77, code: 'FlareDailyReport_V' }, 201);
      if (p === '/api/v1/sources/77/stream-config') return json(Roles);
      if (p === '/api/v1/calc-subjects/streams' && method === 'POST') {
        if (streamRefusal !== null) return streamRefusal;
        streams = [Subject];
        return json({ ...(JSON.parse(String(init?.body)) as object), id: 41 }, 201);
      }
      if (p === '/api/v1/registries' && method === 'POST') {
        return json({ id: 12, code: 'FlareDailyReport_V', nameL10n: { en: 'FlareDailyReport_V' }, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'Manual', definitionVersion: 1 }, 201);
      }
      if (p === '/api/v1/registries/FlareDailyReport_V/definition' && method === 'PUT') {
        registries = [
          {
            id: 12,
            code: 'FlareDailyReport_V',
            nameL10n: { en: 'FlareDailyReport_V' },
            fields: [
              { id: 120, code: 'ID', dataType: 'String', nameL10n: { en: 'ID' }, isRequired: false, isScopeField: true, lookupRegistryDefId: null, unitId: null },
              { id: 121, code: 'Modified', dataType: 'Date', nameL10n: { en: 'Modified' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null },
              { id: 122, code: 'StartTime', dataType: 'Date', nameL10n: { en: 'StartTime' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null },
              { id: 123, code: 'Volume', dataType: 'Decimal', nameL10n: { en: 'Volume' }, isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null },
            ],
            isHierarchical: false,
            isTemporal: false,
            sourceKind: 'Manual',
          },
        ];
        return json({ definitionVersion: 2 });
      }
      if (p === '/api/v1/registries') return json(registries);
      return json({});
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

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

async function pickOption(input: HTMLElement, option: RegExp | string): Promise<void> {
  await waitFor(() => expect(input).toHaveProperty('disabled', false));
  fireEvent.click(input);
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

/** Кроки 1–2 → крок 3. */
async function toDestination(): Promise<void> {
  fireEvent.click(await found('[data-wizard-item="FlareDailyReport_V"]'));
  await waitFor(() => expect(next()).toHaveProperty('disabled', false));
  fireEvent.click(next());
  await found('[data-wizard-columns-table]');
  await waitFor(() => expect(next()).toHaveProperty('disabled', false));
  fireEvent.click(next());
  await found('[data-wizard-destination]');
}

function writes(): string[] {
  return calls.filter((call) => call.method !== 'GET' && !call.path.endsWith('/objects/preview')).map((call) => `${call.method} ${call.path}`);
}

function render(): void {
  renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} onCreated={onCreated} />);
}

const onCreated = vi.fn();

describe('PI wizard — створення потоку й довідника тут же (integ-pi-wizard-inline-create)', () => {
  it('AC-0: FlareDailyReport_V → потоку немає → «+ New stream» → створено й вибрано → «Create» робить його входом', async () => {
    Permissions = ['Integration.Manage', 'Calculation.ManageSourceBinding'];
    stub();
    render();
    await toDestination();

    await pickOption(await found('[data-wizard-stream]'), /piWizard\.newStream(?![A-Za-z])/);
    await found('[data-wizard-inline="stream"]');
    expect((document.querySelector('[data-wizard-new-stream-code]') as HTMLInputElement).value).toBe('FlareDailyReport_V');
    // Без методології «Create stream» недоступний.
    expect(document.querySelector('[data-wizard-new-stream-create]')).toHaveProperty('disabled', true);
    await pickOption(await found('[data-wizard-new-stream-methodology]'), /^FLARE/);
    await waitFor(() => expect(document.querySelector('[data-wizard-new-stream-create]')).toHaveProperty('disabled', false));
    fireEvent.click(document.querySelector('[data-wizard-new-stream-create]') as HTMLElement);

    // Форма закрилась, новий потік вибрано; майстер — на тому ж кроці.
    await waitFor(() => expect(document.querySelector('[data-wizard-inline="stream"]')).toBeNull());
    await waitFor(() =>
      expect((document.querySelector('[data-wizard-stream]') as HTMLInputElement).value).toBe('FlareDailyReport_V — FlareDailyReport_V (FLARE)'),
    );
    expect(document.querySelector('[data-wizard-destination="Calc"]')).not.toBeNull();
    const created = calls.find((call) => call.path === '/api/v1/calc-subjects/streams');
    expect(created?.body).toMatchObject({
      id: null,
      code: 'FlareDailyReport_V',
      methodologyId: 9,
      dataSourceId: 3,
      sourceEntityId: 77,
      eventIdColumn: 'ID',
      keyColumns: ['ID'],
      rangeColumn: 'StartTime',
      modifiedColumn: 'Modified',
    });

    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await found('[data-wizard-schedule]');
    fireEvent.click(next());
    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(77));
    // Сутність — одна: «Create» продовжує з місця, де її завів «+ New stream».
    expect(writes()).toEqual([
      'POST /api/v1/sources',
      'PUT /api/v1/sources/77/columns',
      'POST /api/v1/calc-subjects/streams',
      'POST /api/v1/calc-subjects/41/inputs',
      'POST /api/v1/collection-schedules',
    ]);
  });

  it('Esc і Cancel закривають лише форму: майстер лишається на кроці 3, нічого не записано', async () => {
    Permissions = ['Integration.Manage', 'Calculation.ManageSourceBinding'];
    stub();
    const onClose = vi.fn();
    renderWithQuery(<PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={onClose} />);
    await toDestination();

    await pickOption(await found('[data-wizard-stream]'), /piWizard\.newStream(?![A-Za-z])/);
    const name = await found('[data-wizard-new-stream-name]');
    fireEvent.keyDown(name, { key: 'Escape' });
    await waitFor(() => expect(document.querySelector('[data-wizard-inline="stream"]')).toBeNull());
    expect(onClose).not.toHaveBeenCalled();
    expect(document.querySelector('[data-wizard-destination="Calc"]')).not.toBeNull();

    await pickOption(await found('[data-wizard-stream]'), /piWizard\.newStream(?![A-Za-z])/);
    fireEvent.click(await found('[data-wizard-new-stream-cancel]'));
    await waitFor(() => expect(document.querySelector('[data-wizard-inline="stream"]')).toBeNull());
    expect(onClose).not.toHaveBeenCalled();
    expect(writes()).toEqual([]);
  });

  it('код зайнятий: відмова біля поля «Code», форма й майстер лишаються', async () => {
    Permissions = ['Integration.Manage', 'Calculation.ManageSourceBinding'];
    stub();
    streamRefusal = json(
      {
        status: 409,
        title: 'Conflict',
        errorCode: 'ECR-CALC-0409',
        detail: 'Code FlareDailyReport_V is already taken.',
        messageKey: 'err.ECR-CALC-0409.calcSubjectCodeTaken',
      },
      409,
    );
    render();
    await toDestination();

    await pickOption(await found('[data-wizard-stream]'), /piWizard\.newStream(?![A-Za-z])/);
    await pickOption(await found('[data-wizard-new-stream-methodology]'), /^FLARE/);
    fireEvent.click(await found('[data-wizard-new-stream-create]'));

    const code = await found('[data-wizard-new-stream-code]');
    await waitFor(() => expect(code.getAttribute('aria-invalid')).toBe('true'));
    expect(document.querySelector('[data-wizard-inline="stream"]')).not.toBeNull();
    expect((document.querySelector('[data-wizard-stream]') as HTMLInputElement).value).toBe('');
  });

  it('«+ New registry»: поля з кроку 2 (Key — ключове), опис опубліковано з If-Match, довідник вибрано й зіставлено', async () => {
    Permissions = ['Integration.Manage', 'Registry.EditDefinition', 'Registry.Publish'];
    stub();
    render();
    await toDestination();
    await waitFor(() => expect(document.querySelector('[data-wizard-destination="Registry"]')).not.toBeNull());

    await pickOption(await found('[data-wizard-registry]'), /piWizard\.newRegistry(?![A-Za-z])/);
    await found('[data-wizard-new-registry-fields="4"]');
    fireEvent.click(await found('[data-wizard-new-registry-create]'));

    await waitFor(() => expect(document.querySelector('[data-wizard-inline="registry"]')).toBeNull());
    await waitFor(() => expect((document.querySelector('[data-wizard-registry]') as HTMLInputElement).value).toBe('FlareDailyReport_V'));
    const definition = calls.find((call) => call.method === 'PUT' && call.path.endsWith('/definition'));
    expect(definition?.ifMatch).toBe('"1"');
    expect((definition?.body as { fields: { code: string; isKey: boolean; dataType: string }[] }).fields.map((f) => [f.code, f.isKey, f.dataType])).toEqual([
      ['ID', true, 'String'],
      ['Modified', false, 'Date'],
      ['StartTime', false, 'Date'],
      ['Volume', false, 'Decimal'],
    ]);

    await waitFor(() => expect(next()).toHaveProperty('disabled', false));
    fireEvent.click(next());
    await found('[data-wizard-schedule]');
    fireEvent.click(next());
    await waitFor(() => expect(writes()).toContain('POST /api/v1/collection-schedules'));
    const maps = calls.filter((call) => call.path === '/api/v1/entity-field-maps').map((call) => call.body as { sourceField: string; targetRegistryFieldDefId: number });
    expect(maps.map((map) => [map.sourceField, map.targetRegistryFieldDefId])).toEqual([
      ['ID', 120],
      ['Modified', 121],
      ['StartTime', 122],
      ['Volume', 123],
    ]);
    expect(writes().slice(0, 3)).toEqual(['POST /api/v1/registries', 'PUT /api/v1/registries/FlareDailyReport_V/definition', 'POST /api/v1/sources']);
  });

  it('без Registry.Publish пункту «+ New registry» немає (вибір лише наявного)', async () => {
    Permissions = ['Integration.Manage', 'Registry.EditDefinition'];
    stub();
    registries = [{ id: 5, code: 'Flares', nameL10n: { en: 'Flares' }, fields: [], isHierarchical: false, isTemporal: false, sourceKind: 'External' }];
    render();
    await toDestination();
    await waitFor(() => expect(document.querySelector('[data-wizard-destination="Registry"]')).not.toBeNull());

    const input = await found('[data-wizard-registry]');
    await waitFor(() => expect(input).toHaveProperty('disabled', false));
    fireEvent.click(input);
    await screen.findByRole('option', { name: 'Flares' });
    expect(screen.queryByRole('option', { name: /piWizard\.newRegistry/ })).toBeNull();
  });
});
