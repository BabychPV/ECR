import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { JSX } from 'react';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { language } from '@/shared/i18n';
import { findConnectionPage } from './connectionPage';

/**
 * Створення, правка й видалення з'єднань на `/admin/sources` (`UI-09`, крок 2).
 *
 * ⛔ Рендериться ВСЯ сторінка, а запити ловляться на рівні `fetch`: доказ у
 * тому, що на сервер пішов саме той метод, шлях і тіло, а не що компонент
 * викликав якусь функцію.
 */
const Connection = {
  catalog: 'ProdAF',
  code: 'PI-MAIN',
  collectionSchedules: 0,
  endpoint: 'https://pi.example.invalid/piwebapi',
  hasSecret: false,
  authMode: 'Windows',
  hasPassword: false,
  credentialsState: 'Ok',
  credentialsRejectedAt: null,
  userName: null,
  id: 7,
  isActive: true,
  maxParallel: 4,
  nameL10n: { en: 'Main PI server', ru: 'Основной сервер PI' },
  rowVersion: 'AAAAAAAAB9E=',
  secondaryEndpoint: null,
  sourceEntities: 0,
  transport: 'PiWebApi',
};

/** Версія, яку сервер називає чинною у відмові `409 dataSourceChanged`. */
const FreshVersion = 'AAAAAAAAB+8=';

function changed(rowVersion = FreshVersion): Response {
  return json(
    {
      title: 'Conflicting state',
      status: 409,
      errorCode: 'ECR-JOB-0409',
      correlationId: 'c-409',
      detail: 'Someone else changed this data source after you read it.',
      messageKey: 'err.ECR-JOB-0409.dataSourceChanged',
      rowVersion,
    },
    409,
  );
}

interface Call {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
  readonly headers: Headers;
}

let calls: Call[] = [];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/**
 * Профіль, перелік і відповідь на ЗМІНУ (`POST`/`PUT`/`DELETE`) — за вибором тесту.
 */
function respond({
  permissions = ['Integration.View', 'Integration.Manage'],
  change = () => json(Connection),
  list = () => [Connection],
  impact = () => null,
}: {
  permissions?: string[];
  change?: (call: Call) => Response;
  list?: () => unknown[];
  impact?: () => unknown;
} = {}): void {
  calls = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      const method = init?.method ?? 'GET';
      const call: Call = {
        method,
        path,
        body: init?.body === undefined ? undefined : JSON.parse(String(init.body)),
        headers: new Headers(init?.headers),
      };

      calls.push(call);

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (method !== 'GET') return change(call);

      if (path.endsWith('/api/v1/data-sources')) return json(list());
      if (path.endsWith('/api/v1/sources')) return json([]);
      if (path.endsWith('/delete-impact')) return json(impact());
      if (path.endsWith('/api/v1/source-deletions')) return json([]);

      return json(null);
    }),
  );
}

function Location(): JSX.Element {
  return <output data-testid="location">{useLocation().search}</output>;
}

function show(entry = '/admin/sources'): void {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <SourcesPage />
          <Location />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function listReads(): number {
  return calls.filter((call) => call.method === 'GET' && call.path.endsWith('/api/v1/data-sources'))
    .length;
}

function changes(): Call[] {
  return calls.filter((call) => call.method !== 'GET');
}

async function form(): Promise<HTMLElement> {
  return waitFor(() => {
    const node = document.querySelector<HTMLElement>('[data-data-source-form]');
    expect(node, 'форма з\'єднання').not.toBeNull();

    return node as HTMLElement;
  });
}

function field(scope: HTMLElement, label: RegExp): HTMLInputElement {
  return within(scope).getByLabelText(label) as HTMLInputElement;
}

function type(scope: HTMLElement, label: RegExp, value: string): void {
  fireEvent.change(field(scope, label), { target: { value } });
}

/** Текст помилки, прив'язаної до поля (`aria-describedby`). */
function errorOf(input: HTMLInputElement): string {
  const ids = (input.getAttribute('aria-describedby') ?? '').split(/\s+/).filter(Boolean);

  return ids.map((id) => document.getElementById(id)?.textContent ?? '').join(' ');
}

async function openCreate(): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: /sources\.newConnection/ }));

  return form();
}

async function openEdit(): Promise<HTMLElement> {
  const drawer = await findConnectionPage();
  fireEvent.click(await within(drawer).findByRole('button', { name: /sources\.editConnection/ }));

  return form();
}

/**
 * ⛔ Форма з'єднання — окремий чанк (`lazyDataSourceForm.ts`), і `form()`
 * чекає її типову 1 с `waitFor`. Холодний `import()` форми — 22–77 мс у
 * спокої, 120–240 мс під навантаженням, а в повному прогоні ще й у черзі
 * перетворення модулів разом з рештою воркерів; 2026-09-21 так упали всі
 * шість тестів із формою одним прогоном («форма з'єднання: expected null not
 * to be null»). Прогрів модуля не обходить лінивості: форма й далі
 * монтується через `lazy()` сторінки.
 */
beforeAll(async () => {
  await import('@/features/integration/DataSourceFormModal');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("З'єднання: створення", () => {
  it('кнопки «нове з\'єднання» немає без Integration.Manage', async () => {
    respond({ permissions: ['Integration.View'] });
    show();

    await screen.findByText('Main PI server');

    expect(document.querySelector('[data-new-connection]')).toBeNull();
  });

  it('дзеркало: валідні дані → POST із тілом форми; поля секрету немає; перелік перечитано', async () => {
    respond({ change: () => json({ ...Connection, id: 9, code: 'LAB' }, 201) });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    // ⛔ Q15-06: службовий обліковий запис — поля секрету немає зовсім.
    expect(scope.querySelector('input[type="password"]')).toBeNull();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    type(scope, /^.*sources\.endpoint/, 'Driver={PI SQL Client};AF Server=lab;AF Database=Lims');
    // ⛔ PI SQL Client каталогу не читає (база — AF Database у рядку): поля немає, у тілі — null.
    expect(within(scope).queryByLabelText(/sources\.catalog/)).toBeNull();

    const before = listReads();
    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    await waitFor(() => expect(changes()).toHaveLength(1));

    const [post] = changes();
    expect(post?.method).toBe('POST');
    expect(post?.path).toBe('/api/v1/data-sources');
    expect(post?.body).toEqual({
      code: 'LAB',
      nameL10n: { [language()]: 'Lab feed' },
      // D-212: транспорт не вибирали — типовий PI SQL (views — основний канал).
      transport: 'PiSqlClient',
      endpoint: 'Driver={PI SQL Client};AF Server=lab;AF Database=Lims',
      secondaryEndpoint: null,
      catalog: null,
      maxParallel: null,
      isActive: true,
      secretConfirmation: null,
      confirmEndpointChange: false,
      // P-1126-SRCCRED: новий PiSqlClient — Windows, без логіна й пароля.
      authMode: 'Windows',
      userName: null,
      password: null,
      clearPassword: false,
    });

    await waitFor(() => expect(listReads()).toBeGreaterThan(before));
    await waitFor(() => expect(document.querySelector('[data-data-source-form]')).toBeNull());
  });

  it('422 dataSourceEndpointCarriesSecret — причина БІЛЯ поля адреси, чернетка ціла', async () => {
    respond({
      change: () =>
        json(
          {
            title: 'Invalid request',
            status: 422,
            errorCode: 'ECR-REQ-0422',
            correlationId: 'c-422',
            messageKey: 'err.ECR-REQ-0422.dataSourceEndpointCarriesSecret',
            code: null,
          },
          422,
        ),
    });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    type(scope, /^.*sources\.endpoint/, 'https://user:pass@lab.example.invalid/api');

    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    const endpoint = field(scope, /^.*sources\.endpoint/);

    await waitFor(() =>
      expect(errorOf(endpoint)).toContain('err.ECR-REQ-0422.dataSourceEndpointCarriesSecret'),
    );
    expect(endpoint.getAttribute('aria-invalid')).toBe('true');

    // Не загальний банер, а саме поле.
    expect(within(scope).queryByRole('alert')).toBeNull();

    // Введене не загублене.
    expect(endpoint.value).toBe('https://user:pass@lab.example.invalid/api');
    expect(field(scope, /sources\.name/).value).toBe('Lab feed');
  });

  it('422 dataSourceEndpointCarriesSecret з field=secondaryEndpoint — причина під РЕЗЕРВНОЮ адресою, не під основною', async () => {
    respond({
      change: () =>
        json(
          {
            title: 'Invalid request',
            status: 422,
            errorCode: 'ECR-REQ-0422',
            correlationId: 'c-422',
            messageKey: 'err.ECR-REQ-0422.dataSourceEndpointCarriesSecret',
            field: 'secondaryEndpoint',
          },
          422,
        ),
    });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    type(scope, /^.*sources\.endpoint/, 'https://lab.example.invalid/api');
    type(scope, /sources\.secondaryEndpoint/, 'https://user:pass@lab2.example.invalid/api');

    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    const secondary = field(scope, /sources\.secondaryEndpoint/);
    const endpoint = field(scope, /^.*sources\.endpoint/);

    await waitFor(() =>
      expect(errorOf(secondary)).toContain('err.ECR-REQ-0422.dataSourceEndpointCarriesSecret'),
    );
    expect(secondary.getAttribute('aria-invalid')).toBe('true');

    // ⛔ Основна адреса чиста: показ біля неї казав би людині правити не те поле.
    expect(errorOf(endpoint)).not.toContain('dataSourceEndpointCarriesSecret');
    expect(endpoint.getAttribute('aria-invalid')).not.toBe('true');
    expect(within(scope).queryByRole('alert')).toBeNull();

    expect(secondary.value).toBe('https://user:pass@lab2.example.invalid/api');
  });

  it('422 dataSourceFieldNotRead з field=catalog — причина під КАТАЛОГОМ (лише для читання), значення не загублене', async () => {
    respond({
      change: () =>
        json(
          {
            title: 'Invalid request',
            status: 422,
            errorCode: 'ECR-REQ-0422',
            correlationId: 'c-422',
            messageKey: 'err.ECR-REQ-0422.dataSourceFieldNotRead',
            field: 'catalog',
          },
          422,
        ),
    });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    fireEvent.click(within(scope).getByLabelText(/sources\.transport/));
    fireEvent.click(screen.getByRole('option', { name: 'PiWebApi' }));
    type(scope, /sources\.catalog/, 'ECR');
    fireEvent.click(within(scope).getByLabelText(/sources\.transport/));
    fireEvent.click(screen.getByRole('option', { name: 'PiSqlClient' }));
    type(scope, /^.*sources\.endpoint/, 'Driver={PI SQL Client};AF Server=lab');

    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    const catalog = field(scope, /sources\.catalog/);

    await waitFor(() => expect(errorOf(catalog)).toContain('err.ECR-REQ-0422.dataSourceFieldNotRead'));
    expect(catalog.readOnly).toBe(true);
    expect(catalog.value).toBe('ECR');
    expect(within(scope).queryByRole('alert')).toBeNull();
  });

  // D1: політика адреси (SSRF) — відмова біля поля адреси, а не загальним алертом.
  it.each([
    'dataSourceEndpointScheme',
    'dataSourceEndpointHostForbidden',
    'dataSourceEndpointMalformed',
    'dataSourceEndpointHostNotAllowed',
    'dataSourceEndpointSqlScheme',
    'dataSourceEndpointSqlLinkLocal',
    'dataSourceEndpointSqlForbiddenOption',
    'dataSourceEndpointNotConnectionString',
    'dataSourceEndpointDriverNotAllowed',
  ])('422 %s — причина БІЛЯ поля адреси, без загального алерта', async (key) => {
    respond({
      change: () =>
        json(
          {
            title: 'Invalid request',
            status: 422,
            errorCode: 'ECR-REQ-0422',
            correlationId: 'c-422',
            messageKey: `err.ECR-REQ-0422.${key}`,
            field: 'endpoint',
          },
          422,
        ),
    });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    type(scope, /^.*sources\.endpoint/, 'http://127.0.0.1/x');

    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    const endpoint = field(scope, /^.*sources\.endpoint/);

    await waitFor(() => expect(errorOf(endpoint)).toContain(`err.ECR-REQ-0422.${key}`));
    expect(endpoint.getAttribute('aria-invalid')).toBe('true');
    expect(within(scope).queryByRole('alert')).toBeNull();
    expect(endpoint.value).toBe('http://127.0.0.1/x');
  });
});

describe("З'єднання: правка", () => {
  it('кнопки правки й видалення немає без Integration.Manage', async () => {
    respond({ permissions: ['Integration.View'] });
    show('/admin/sources?panel=PI-MAIN');

    const drawer = await findConnectionPage();
    expect(within(drawer).getByText('ProdAF')).toBeTruthy();

    expect(drawer.querySelector('[data-edit-connection]')).toBeNull();
    expect(drawer.querySelector('[data-delete-connection]')).toBeNull();
  });

  it('дзеркало: PUT на id рядка; назва мовою інтерфейсу поверх інших мов; код не змінюється', async () => {
    respond();
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();

    // Чернетка — з рядка, який бачить людина.
    expect(field(scope, /^.*sources\.endpoint/).value).toBe(Connection.endpoint);
    expect(field(scope, /sources\.code/).disabled).toBe(true);

    type(scope, /sources\.name/, 'Main PI (new)');
    fireEvent.click(within(scope).getByRole('switch', { name: /sources\.isActive/ }));

    const before = listReads();
    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(changes()).toHaveLength(1));

    const [put] = changes();
    expect(put?.method).toBe('PUT');
    expect(put?.path).toBe('/api/v1/data-sources/7');
    expect(put?.body).toEqual({
      code: 'PI-MAIN',
      nameL10n: { ...Connection.nameL10n, [language()]: 'Main PI (new)' },
      transport: 'PiWebApi',
      endpoint: Connection.endpoint,
      secondaryEndpoint: null,
      catalog: 'ProdAF',
      maxParallel: 4,
      isActive: false,
      secretConfirmation: null,
      confirmEndpointChange: false,
      // PiWebApi входу за логіном не має: режим не змінюється (`null`), облікових даних немає.
      authMode: null,
      userName: null,
      password: null,
      clearPassword: false,
    });

    // ⛔ `If-Match` — версія ПОКАЗАНОГО рядка: без неї сервер дає `422`, а
    // чужа правка між читанням і збереженням дає `409`, а не тихе затирання.
    expect(put?.headers.get('If-Match')).toBe(`"${Connection.rowVersion}"`);

    await waitFor(() => expect(listReads()).toBeGreaterThan(before));
  });

  it('409 dataSourceChanged: чернетка ціла, причина видима; «взяти свіжу версію» → перечитано, наступний PUT іде з версією з відмови', async () => {
    const puts: Call[] = [];

    respond({
      change: (call) => {
        puts.push(call);

        return puts.length === 1 ? changed() : json({ ...Connection, rowVersion: 'AAAAAAAACAA=' });
      },
    });
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();

    type(scope, /sources\.name/, 'Main PI (draft)');
    type(scope, /sources\.catalog/, 'OtherAF');
    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    const alert = await within(scope).findByRole('alert');
    expect(alert.textContent).toContain('Someone else changed this data source');

    // Чернетка не загублена.
    expect(field(scope, /sources\.name/).value).toBe('Main PI (draft)');
    expect(field(scope, /sources\.catalog/).value).toBe('OtherAF');

    // ⛔ Зберегти поверх нерозв'язаного конфлікту не можна: той самий PUT зі
    // старою версією дав би той самий 409.
    const save = within(scope).getByRole('button', { name: /common\.save/ }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);

    const before = listReads();
    fireEvent.click(within(scope).getByRole('button', { name: /sources\.reloadCurrent/ }));

    // Рядок перечитано, причина прибрана, а поля людини — ті самі.
    await waitFor(() => expect(listReads()).toBeGreaterThan(before));
    await waitFor(() => expect(within(scope).queryByRole('alert')).toBeNull());
    expect(field(scope, /sources\.name/).value).toBe('Main PI (draft)');
    expect(field(scope, /sources\.catalog/).value).toBe('OtherAF');

    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(puts).toHaveLength(2));

    expect(puts[0]?.headers.get('If-Match')).toBe(`"${Connection.rowVersion}"`);
    expect(puts[1]?.headers.get('If-Match')).toBe(`"${FreshVersion}"`);
    expect(puts[1]?.body).toMatchObject({
      nameL10n: { [language()]: 'Main PI (draft)' },
      catalog: 'OtherAF',
    });

    await waitFor(() => expect(document.querySelector('[data-data-source-form]')).toBeNull());
  });

  it('S3: нова адреса з\'єднання із секретом — поле «секрет ще раз», без нього зберегти не можна; PUT несе введене', async () => {
    respond({ list: () => [{ ...Connection, hasSecret: true }] });
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();
    const save = (): HTMLButtonElement =>
      within(scope).getByRole('button', { name: /common\.save/ }) as HTMLButtonElement;

    // Адреса та сама — поля немає.
    expect(scope.querySelector('input[type="password"]')).toBeNull();

    type(scope, /^.*sources\.endpoint/, 'https://pi2.example.invalid/piwebapi');

    const secret = field(scope, /sources\.secretConfirmation/);
    expect(secret.type).toBe('password');
    expect(scope.textContent).toContain('sources.secretConfirmationHint');
    expect(save().disabled).toBe(true);

    // Адресу повернули — поле зникло: переносити нічого.
    type(scope, /^.*sources\.endpoint/, Connection.endpoint);
    expect(scope.querySelector('input[type="password"]')).toBeNull();
    expect(save().disabled).toBe(false);

    type(scope, /^.*sources\.endpoint/, 'https://pi2.example.invalid/piwebapi');
    type(scope, /sources\.secretConfirmation/, 'Bearer s3cr3t');
    expect(save().disabled).toBe(false);

    fireEvent.click(save());
    await waitFor(() => expect(changes()).toHaveLength(1));

    expect(changes()[0]?.body).toMatchObject({
      endpoint: 'https://pi2.example.invalid/piwebapi',
      secretConfirmation: 'Bearer s3cr3t',
    });
  });

  it('SSRF: нова адреса з\'єднання без секрету (Windows-автентифікація) — потрібне явне підтвердження; PUT несе confirmEndpointChange', async () => {
    respond();
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();
    const save = (): HTMLButtonElement =>
      within(scope).getByRole('button', { name: /common\.save/ }) as HTMLButtonElement;

    // Адреса та сама — підтвердження немає.
    expect(within(scope).queryByLabelText(/sources\.confirmEndpointChange/)).toBeNull();

    type(scope, /^.*sources\.endpoint/, 'https://pi2.example.invalid/piwebapi');

    const confirm = field(scope, /sources\.confirmEndpointChange/);
    expect(confirm.type).toBe('checkbox');
    expect(confirm.checked).toBe(false);
    expect(save().disabled).toBe(true);

    // Адресу повернули — підтвердження зникло: нічого не змінюється.
    type(scope, /^.*sources\.endpoint/, Connection.endpoint);
    expect(within(scope).queryByLabelText(/sources\.confirmEndpointChange/)).toBeNull();
    expect(save().disabled).toBe(false);

    type(scope, /^.*sources\.endpoint/, 'https://pi2.example.invalid/piwebapi');
    fireEvent.click(field(scope, /sources\.confirmEndpointChange/));
    expect(save().disabled).toBe(false);

    fireEvent.click(save());
    await waitFor(() => expect(changes()).toHaveLength(1));

    expect(changes()[0]?.body).toMatchObject({
      endpoint: 'https://pi2.example.invalid/piwebapi',
      confirmEndpointChange: true,
    });
  });

  it('SSRF: 422 dataSourceEndpointChangeUnconfirmed — підтвердження відкриває відмова сервера, повтор несе confirmEndpointChange', async () => {
    const puts: Call[] = [];

    respond({
      list: () => [{ ...Connection, hasSecret: true }],
      change: (call) => {
        puts.push(call);

        return puts.length === 1
          ? json(
              {
                title: 'Invalid request',
                status: 422,
                errorCode: 'ECR-REQ-0422',
                correlationId: 'c-422',
                messageKey: 'err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed',
                field: 'confirmEndpointChange',
                code: 'PI-MAIN',
              },
              422,
            )
          : json(Connection);
      },
    });
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();

    // Клієнт бачить hasSecret і не знає, що секрет — «Negotiate»: поле відкриває сервер.
    type(scope, /sources\.catalog/, 'OtherAF');
    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    const confirm = await waitFor(() => field(scope, /sources\.confirmEndpointChange/));
    await waitFor(() =>
      expect(scope.textContent).toContain('err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed'),
    );
    expect(puts[0]?.body).toMatchObject({ confirmEndpointChange: false });

    fireEvent.click(confirm);
    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]?.body).toMatchObject({ confirmEndpointChange: true });
  });

  it('S3: правка без зміни адреси з\'єднання із секретом — поля немає, секрет не шлеться', async () => {
    respond({ list: () => [{ ...Connection, hasSecret: true }] });
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();

    type(scope, /sources\.catalog/, 'OtherAF');
    expect(scope.querySelector('input[type="password"]')).toBeNull();

    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));
    await waitFor(() => expect(changes()).toHaveLength(1));

    expect(changes()[0]?.body).toMatchObject({ catalog: 'OtherAF', secretConfirmation: null });
  });

  it('S3: 422 dataSourceSecretReentryRequired при створенні — поле секрету з причиною, повтор несе введене', async () => {
    const posts: Call[] = [];

    respond({
      change: (call) => {
        posts.push(call);

        return posts.length === 1
          ? json(
              {
                title: 'Invalid request',
                status: 422,
                errorCode: 'ECR-REQ-0422',
                correlationId: 'c-422',
                messageKey: 'err.ECR-REQ-0422.dataSourceSecretReentryRequired',
                field: 'secretConfirmation',
                code: 'LAB',
              },
              422,
            )
          : json({ ...Connection, id: 9, code: 'LAB' }, 201);
      },
    });
    show();

    await screen.findByText('Main PI server');
    const scope = await openCreate();

    type(scope, /sources\.code/, 'LAB');
    type(scope, /sources\.name/, 'Lab feed');
    type(scope, /^.*sources\.endpoint/, 'https://lab.example.invalid/piwebapi');
    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    // Клієнт не знає, що під код LAB уже є секрет, — поле відкриває відмова сервера.
    const secret = await waitFor(() => field(scope, /sources\.secretConfirmation/));
    await waitFor(() =>
      expect(errorOf(secret)).toContain('err.ECR-REQ-0422.dataSourceSecretReentryRequired'),
    );
    expect(secret.getAttribute('aria-invalid')).toBe('true');
    expect(within(scope).queryByRole('alert')).toBeNull();

    type(scope, /sources\.secretConfirmation/, 'Bearer s3cr3t');
    fireEvent.click(within(scope).getByRole('button', { name: /sources\.create/ }));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[1]?.body).toMatchObject({ code: 'LAB', secretConfirmation: 'Bearer s3cr3t' });
  });

  it('відмова правки не губить чернетку й показує причину', async () => {
    respond({
      change: () =>
        json(
          {
            title: 'Invalid request',
            status: 422,
            errorCode: 'ECR-REQ-0422',
            correlationId: 'c-422',
            detail: 'A data source needs a name in at least one language.',
            messageKey: 'err.ECR-REQ-0422.dataSourceInvalid',
          },
          422,
        ),
    });
    show('/admin/sources?panel=PI-MAIN');

    const scope = await openEdit();

    type(scope, /sources\.name/, 'Main PI (draft)');
    type(scope, /sources\.catalog/, 'OtherAF');
    fireEvent.click(within(scope).getByRole('button', { name: /common\.save/ }));

    const alert = await within(scope).findByRole('alert');
    expect(alert.textContent).toContain('A data source needs a name');

    expect(field(scope, /sources\.name/).value).toBe('Main PI (draft)');
    expect(field(scope, /sources\.catalog/).value).toBe('OtherAF');
  });
});

describe("З'єднання: видалення (integ-source-delete-cascade — діалог наслідків, кошик)", () => {
  const Impact = {
    kind: 'DataSource',
    id: 7,
    code: 'PI-MAIN',
    name: 'PI-MAIN',
    version: Connection.rowVersion,
    impactHash: 'h1',
    retentionDays: 30,
    blocker: null,
    blockers: [],
    running: [],
    counts: {},
    groups: [],
  };

  async function confirmDeletion(): Promise<HTMLElement> {
    const drawer = await findConnectionPage();
    // F294: видалення — у меню «More actions» сторінки з'єднання.
    fireEvent.click(await within(drawer).findByRole('button', { name: /sources\.page\.moreActions/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: /sources\.deleteConnection/ }));

    const dialog = await waitFor(() => {
      const node = document.querySelector<HTMLElement>('[data-source-delete-dialog="DataSource"]');
      expect(node?.querySelector('[data-source-delete-submit]')).toBeTruthy();
      return node as HTMLElement;
    });
    // ⛔ Нічого не змінюється до підтвердження назвою.
    expect(changes()).toHaveLength(0);

    fireEvent.change(dialog.querySelector('[data-source-delete-reason]')!, { target: { value: 'retired' } });
    fireEvent.change(dialog.querySelector('[data-source-delete-confirm]')!, { target: { value: 'PI-MAIN' } });
    fireEvent.click(dialog.querySelector('[data-source-delete-submit]')!);

    return dialog;
  }

  const impactReads = () => calls.filter((c) => c.path.endsWith('/delete-impact')).length;

  it('202 — перелік перечитано, сторінка повертається до переліку', async () => {
    respond({
      impact: () => Impact,
      change: () => json({ deletionId: 3, jobId: 'job-3', purgeAfter: '2027-01-16T00:00:00Z' }, 202),
    });
    show('/admin/sources?panel=PI-MAIN');

    const before = listReads();
    await confirmDeletion();

    await waitFor(() => expect(changes()).toHaveLength(1));
    expect(changes()[0]?.method).toBe('DELETE');
    expect(changes()[0]?.path).toBe('/api/v1/data-sources/7');
    expect(changes()[0]?.headers.get('If-Match')).toBe(`"${Connection.rowVersion}"`);
    expect(changes()[0]?.body).toEqual({ confirmName: 'PI-MAIN', reason: 'retired', impactHash: 'h1' });

    await waitFor(() => expect(listReads()).toBeGreaterThan(before));
    await waitFor(() => expect(screen.getByTestId('location').textContent).toBe(''));
  });

  it('заголовок діалогу — з назвою одразу, поки наслідки ще вантажаться (тестер b85, MED)', async () => {
    respond({ impact: () => Impact });
    const answer = globalThis.fetch;
    // Перегляд наслідків «висить»: решта відповідей — як завжди.
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL, init?: RequestInit) =>
        String(input).includes('/delete-impact') ? new Promise<Response>(() => undefined) : answer(input, init),
      ),
    );
    show('/admin/sources?panel=PI-MAIN');

    const drawer = await findConnectionPage();
    // F294: видалення — у меню «More actions» сторінки з'єднання.
    fireEvent.click(await within(drawer).findByRole('button', { name: /sources\.page\.moreActions/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: /sources\.deleteConnection/ }));

    const dialog = await waitFor(() => {
      const node = document.querySelector<HTMLElement>('[data-source-delete-dialog="DataSource"]');
      expect(node).toBeTruthy();
      return node as HTMLElement;
    });
    const title = document.querySelector('.mantine-Modal-title')?.textContent ?? dialog.textContent ?? '';
    expect(title).toContain('PI-MAIN');
    expect(dialog.querySelector('[data-source-delete-submit]')).toBeNull();
  });

  it('409 deleteImpactChanged — причина в діалозі, наслідки перечитано, повтору немає', async () => {
    respond({
      impact: () => Impact,
      change: () =>
        json(
          {
            title: 'Conflicting state',
            status: 409,
            errorCode: 'ECR-JOB-0409',
            correlationId: 'c-409',
            detail: 'What will be deleted changed after you opened the list.',
            messageKey: 'err.ECR-JOB-0409.deleteImpactChanged',
          },
          409,
        ),
    });
    show('/admin/sources?panel=PI-MAIN');

    const dialog = await confirmDeletion();
    const before = impactReads();

    await waitFor(() => expect(dialog.textContent).toContain('What will be deleted changed'));
    await waitFor(() => expect(impactReads()).toBeGreaterThan(before));
    expect(changes()).toHaveLength(1);
    expect(screen.getByTestId('location').textContent).toBe('?panel=PI-MAIN');
  });
});
