import { afterEach, describe, expect, it, vi, beforeAll } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentHeaderPanel } from '@/features/documents/DocumentHeaderPanel';
import { showDone } from '@/shared/ui/notify';
import { flushUnsaved, hasUnsavedChanges, unsavedCount } from '@/shared/ui/unsavedSources';
import { testTheme } from '@/test/render';
import { LookupEntriesStaleTimeMs } from '@/features/registries/lookupEntriesStaleTime';

/**
 * Панель шапки документа: `GET/PATCH /api/v1/documents/{id}/header`.
 *
 * ⛔ Сервер — справжній `fetch`-стаб із тілом `application/problem+json`, той
 * самий прийом, що `BusinessKeyChangeAction.test.tsx`: через тест іде той
 * самий розбір відмови (`apiFetch` → `EcrApiError` → `problemText`), що й у
 * продукті — не замокана функція показу помилки.
 */
/** A1-02: мова інтерфейсу для розбору набраної дати; `null` — справжня `language()`. */
const ui = vi.hoisted(() => ({ language: null as string | null }));

vi.mock('@/shared/i18n', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/shared/i18n')>();
  return { ...original, language: () => ui.language ?? original.language() };
});

vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));

const DocumentId = 11;

/** Версія шапки з `GET` — її панель зобов'язана повернути в `baseVersion` (C2). */
const HeaderVersion = 'HDR-V1';

/** Версія після успішного `PATCH`. */
const SavedVersion = 'HDR-V2';

interface HeaderField {
  code: string;
  dataType: string;
  headerFieldDefId: number;
  isRequired: boolean;
  label: { values: Record<string, string> };
  value: unknown;
  lookupRegistryDefId?: number | null;
}

function field(patch: Partial<HeaderField>): HeaderField {
  return {
    code: 'CODE',
    dataType: 'String',
    headerFieldDefId: 1,
    isRequired: false,
    label: { values: { en: 'Label' } },
    value: null,
    ...patch,
  };
}

/** Довідник — фікстура `GET /api/v1/registries` (`RegistryDefDto`). */
interface RegistryDef {
  code: string;
  fields: unknown[];
  id: number;
  isHierarchical: boolean;
  isTemporal: boolean;
  nameL10n: { values: Record<string, string> };
  /** Вид цілі за ознакою сервера; без поля - звичайний довідник. */
  kind?: 'Dictionary' | 'PermitHeader' | 'PermitGroup';
}

function registryDef(patch: Partial<RegistryDef> & { id: number; code: string }): RegistryDef {
  return {
    fields: [],
    isHierarchical: false,
    isTemporal: false,
    nameL10n: { values: { en: patch.code } },
    ...patch,
  };
}

/** Запис довідника — фікстура `GET /api/v1/registries/{code}/entries` (`RegistryEntryDto`). */
interface RegistryEntry {
  code: string;
  display: string;
  id: number;
  parentEntryId: number | null;
  validFrom: string | null;
  validTo: string | null;
  /** Лише в піклері групи типів дозволів. */
  typeCode?: string;
  typeName?: string;
}

function registryEntry(patch: Partial<RegistryEntry> & { id: number; display: string }): RegistryEntry {
  return {
    code: String(patch.id),
    parentEntryId: null,
    validFrom: null,
    validTo: null,
    ...patch,
  };
}

interface Sent {
  url: string;
  method: string;
  body: unknown;
}

const sent: Sent[] = [];

/** Одиниці — фікстура `GET /api/v1/units` (`UnitRef`). */
const UnitsFixture = [
  { id: 21, code: 'kg', dimensionCode: 'Mass', dimensionId: 1, factorToBase: '1', offsetToBase: '0' },
  { id: 22, code: 't', dimensionCode: 'Mass', dimensionId: 1, factorToBase: '1000', offsetToBase: '0' },
];

/** Кожен GET `…/entries`: код довідника і сирий рядок запиту (без `?`). */
interface EntriesRequest {
  code: string;
  query: string | null;
}

const entriesRequests: EntriesRequest[] = [];

/** Скільки разів панель читала шапку (`GET …/header`). */
const headerGets = { count: 0 };

/** Права `GET /api/v1/me`; `null` — профіль не віддається (як було до перевірки `Registry.View`). */
const me = { permissions: null as string[] | null };

/** Відповідь `GET /registries?…&documentId=` (цілі одного документа); `null` — 403, обирати нема чого. */
const documentTargets = { list: null as readonly RegistryDef[] | null };

function mockServer(
  fields: HeaderField[],
  patchResponse?: { status: number; body?: unknown },
  registries?: { list: readonly RegistryDef[]; entries: Readonly<Record<string, readonly RegistryEntry[]>> },
): void {
  sent.length = 0;
  entriesRequests.length = 0;
  headerGets.count = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');

      if (url.endsWith(`/api/v1/documents/${String(DocumentId)}/header`) && method === 'GET') {
        headerGets.count += 1;
        return new Response(JSON.stringify({ fields, version: HeaderVersion }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.endsWith(`/api/v1/documents/${String(DocumentId)}/header`) && method === 'PATCH') {
        sent.push({
          url,
          method,
          body: init?.body === undefined ? undefined : (JSON.parse(String(init.body)) as unknown),
        });

        const response = patchResponse ?? { status: 200, body: { fields, version: SavedVersion } };

        return response.body === undefined
          ? new Response(null, { status: response.status })
          : new Response(JSON.stringify(response.body), {
              status: response.status,
              headers: { 'Content-Type': 'application/problem+json' },
            });
      }

      if (url.endsWith('/api/v1/me') && method === 'GET' && me.permissions !== null) {
        return new Response(JSON.stringify({ permissions: me.permissions }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // ⚠ Той самий двокроковий резолв, що `DocumentGrid.tsx` для Lookup-
      // колонок сітки: перелік довідників (ID → код), тоді записи ЗА КОДОМ.
      if (url.endsWith('/api/v1/registries?includePermitHeaders=true') && method === 'GET') {
        return new Response(JSON.stringify(registries?.list ?? []), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.endsWith(`/api/v1/registries?includePermitHeaders=true&documentId=${String(DocumentId)}`) && method === 'GET') {
        return documentTargets.list === null
          ? new Response(
              JSON.stringify({
                title: 'Forbidden', status: 403, errorCode: 'ECR-AUTH-0403', correlationId: 'cid-targets',
                detail: 'Requires permission Registry.View', messageKey: 'err.ECR-AUTH-0403.permission',
              }),
              { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
            )
          : new Response(JSON.stringify(documentTargets.list), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      // ⚠ `?asOf=…` — лише для ТЕМПОРАЛЬНОГО довідника (`GetRegistryEntriesHandler`
      // фікс, той самий PR): шлях звіряється БЕЗ рядка запиту, а сам URL
      // записується в `entriesRequests` нижче — тест «Lookup з temporal-
      // довідником» перевіряє САМЕ query-параметр. Окремий масив, а не
      // спільний `sent`: той рахує лише `PATCH …/header`, і GET `/entries`
      // серед Lookup-полів приходить ДО кліку «Зберегти» — потрапивши в
      // `sent`, він зламав би `sent.length === 1` у сусідніх тестах.
      const [entriesPath, entriesQuery] = url.split('?');
      const entriesMatch = /\/api\/v1\/registries\/([^/]+)\/entries$/.exec(entriesPath ?? '');
      if (entriesMatch !== null && method === 'GET') {
        const code = decodeURIComponent(entriesMatch[1] ?? '');
        entriesRequests.push({ code, query: entriesQuery ?? null });
        return new Response(JSON.stringify(registries?.entries[code] ?? []), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // ⚠ `R-01`: перелік одиниць для полів `Unit`.
      if (url.endsWith('/api/v1/units') && method === 'GET') {
        return new Response(JSON.stringify(UnitsFixture), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${method} ${url}`);
    }),
  );
}

function show(options: {
  fields: HeaderField[];
  canEdit?: boolean;
  patchResponse?: { status: number; body?: unknown };
  registries?: { list: readonly RegistryDef[]; entries: Readonly<Record<string, readonly RegistryEntry[]>> };
}): QueryClient {
  mockServer(options.fields, options.patchResponse, options.registries);

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <DocumentHeaderPanel documentId={DocumentId} canEdit={options.canEdit ?? true} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

afterEach(() => {
  me.permissions = null;
  documentTargets.list = null;
  vi.unstubAllGlobals();
  vi.mocked(showDone).mockClear();
});


/**
 * ⛔ Прогрів чанка поля дати. Холодний `import('@mantine/dates')` під
 * навантаженням повного прогону — понад секунду, тобто довше за типовий
 * `waitFor`, і тест «Date рендериться» падав не через код. Поле й далі
 * монтується через `lazy()` — прогрівається модуль, не обхід (як у
 * `PeriodsPage.reopenWindow.test.tsx`).
 */
beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
});

describe('DocumentHeaderPanel: порожній перелік полів', () => {
  it('панель не рендериться ВЗАГАЛІ — порожній масив не помилка', async () => {
    show({ fields: [] });

    // ⛔ Мутаційний доказ: заміни цю умову на «завжди показувати» — і
    // `document-header-panel` з'явиться в DOM попри порожній перелік.
    await waitFor(() => {
      expect(screen.queryByTestId('document-header-panel')).toBeNull();
    });

    // Даємо мікрозадачам розв'язатися, щоб переконатись — це стійкий стан,
    // а не проміжний кадр завантаження.
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByTestId('document-header-panel')).toBeNull();
  });
});

describe('DocumentHeaderPanel: readonly без права на запис', () => {
  it('canEdit=false — поля недоступні для редагування, кнопки збереження немає', async () => {
    show({
      fields: [field({ code: 'NOTE', dataType: 'String', value: 'привіт' })],
      canEdit: false,
    });

    const input = await screen.findByLabelText('Label');

    // ⛔ Мутаційний доказ: прибери `disabled={!canEdit || …}` — цей рядок
    // почервоніє, бо поле стане редагованим попри відсутність гранта Write.
    expect(input.hasAttribute('disabled')).toBe(true);

    expect(screen.queryByRole('button', { name: '⟦common.save⟧' })).toBeNull();
  });

  it('canEdit=true — поле доступне для редагування', async () => {
    show({ fields: [field({ code: 'NOTE', dataType: 'String', value: 'привіт' })] });

    const input = await screen.findByLabelText('Label');
    expect(input.hasAttribute('disabled')).toBe(false);
  });
});

describe('DocumentHeaderPanel: ECR-HDR-0422 — конкретне повідомлення каталогу', () => {
  it('банер показує РЕЧЕННЯ сервера, а не узагальнену відмову', async () => {
    show({
      fields: [field({ code: 'QTY', dataType: 'Int', value: 5 })],
      patchResponse: {
        status: 422,
        body: {
          title: 'Unprocessable Entity',
          status: 422,
          errorCode: 'ECR-HDR-0422',
          correlationId: 'cid-hdr-422',
          detail: 'Поле «QTY» очікує ціле число, отримано текст.',
          messageKey: 'err.ECR-HDR-0422',
        },
      },
    });

    const input = await screen.findByLabelText('Label');
    fireEvent.change(input, { target: { value: '6' } });

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    const alert = await screen.findByRole('alert');

    // ⛔ Мутаційний доказ: підмінити показ на узагальнене «щось пішло не
    // так» (наприклад, `t('common.saveFailed')` замість `shown.detail`) — і
    // цей рядок почервоніє, бо саме РЕЧЕННЯ сервера з екрана пропаде.
    expect(alert.textContent).toContain('Поле «QTY» очікує ціле число, отримано текст.');
    expect(alert.textContent).toContain('ECR-HDR-0422');
  });

  it('без messageKey подробиця НЕ показується — лишається лише назва (доказ, що показ саме каталожний)', async () => {
    show({
      fields: [field({ code: 'QTY', dataType: 'Int', value: 5 })],
      patchResponse: {
        status: 422,
        body: {
          title: 'Unprocessable Entity',
          status: 422,
          errorCode: 'ECR-HDR-0422',
          correlationId: 'cid-hdr-422-raw',
          detail: 'raw developer message, not for users',
        },
      },
    });

    const input = await screen.findByLabelText('Label');
    fireEvent.change(input, { target: { value: '6' } });
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    const alert = await screen.findByRole('alert');
    expect(alert.textContent).not.toContain('raw developer message');
  });
});

describe('DocumentHeaderPanel: збереження', () => {
  it('надсилає лише ЗМІНЕНІ поля', async () => {
    show({
      fields: [
        field({ code: 'A', dataType: 'String', value: 'стара' }),
        field({ code: 'B', dataType: 'String', value: 'незмінна', label: { values: { en: 'B' } } }),
      ],
    });

    const inputA = await screen.findByLabelText('Label');
    fireEvent.change(inputA, { target: { value: 'нова' } });

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));

    expect(sent[0]).toMatchObject({
      url: `/api/v1/documents/${String(DocumentId)}/header`,
      method: 'PATCH',
    });

    // ⛔ Мутаційний доказ: надішли ВСІ поля замість лише змінених — цей
    // рядок почервоніє, бо `B` з'явиться в тілі запиту.
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'A', isEmpty: false, value: 'нова' }],
      baseVersion: HeaderVersion,
    });

    expect(showDone).toHaveBeenCalled();
  });

  it('409 ECR-DOC-0409: показує причину і перечитує шапку — набране людиною лишається (AN-104 / D1-04)', async () => {
    show({
      fields: [field({ code: 'A', dataType: 'String', value: 'стара' })],
      patchResponse: {
        status: 409,
        body: {
          title: 'Conflict',
          status: 409,
          errorCode: 'ECR-DOC-0409',
          correlationId: 'cid-hdr-409',
          detail: 'Someone else changed the document header after you opened it.',
          messageKey: 'err.ECR-DOC-0409.headerStale',
        },
      },
    });

    const input = await screen.findByLabelText('Label');
    fireEvent.change(input, { target: { value: 'моя' } });
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('Someone else changed the document header');

    // ⛔ Мутаційний доказ: без перечитування після конфлікту панель лишила б
    // стару версію, і повторне «Зберегти» знову впало б у 409.
    await waitFor(() => expect(headerGets.count).toBe(2));

    // ✎ AN-104 (`D1-04`): доти тут чекали «стара» — `409` стирав чернетку. Чуже
    // значення поля `A` не змінилось, тож набране людиною лишається, і конфлікту
    // полів немає. Розбіжні поля — `DocumentHeaderPanel.conflict.test.tsx`.
    expect((input as HTMLInputElement).value).toBe('моя');
    expect(screen.queryByTestId('document-header-conflict')).toBeNull();
  });

  it('непорушене поле без значення НЕ вважається зміненим (порожній текст ≡ null)', async () => {
    show({ fields: [field({ code: 'NOTE', dataType: 'String', value: null })] });

    await screen.findByLabelText('Label');

    // Кнопка збереження вимкнена, доки нічого не змінено.
    const button = await screen.findByRole('button', { name: '⟦common.save⟧' });
    expect(button.hasAttribute('disabled')).toBe(true);
  });

  it('Bool: не показаний як змінений, доки чекбокс не торкнулись (немає хибного dirty на null)', async () => {
    show({ fields: [field({ code: 'FLAG', dataType: 'Bool', value: null })] });

    await screen.findByLabelText('Label');

    const button = await screen.findByRole('button', { name: '⟦common.save⟧' });
    expect(button.hasAttribute('disabled')).toBe(true);
  });

  it('Decimal: приведення значення йде через ту саму coerce(), що й комірка сітки', async () => {
    show({ fields: [field({ code: 'AMOUNT', dataType: 'Decimal', value: '5.0000000000' })] });

    const input = await screen.findByLabelText('Label');

    // Той самий текст, лише інакше записаний, — НЕ зміна.
    fireEvent.change(input, { target: { value: '5' } });
    expect((await screen.findByRole('button', { name: '⟦common.save⟧' })).hasAttribute('disabled')).toBe(
      true,
    );

    fireEvent.change(input, { target: { value: '6' } });
    const button = await screen.findByRole('button', { name: '⟦common.save⟧' });
    expect(button.hasAttribute('disabled')).toBe(false);

    fireEvent.click(button);
    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'AMOUNT', isEmpty: false, value: '6' }],
      baseVersion: HeaderVersion,
    });
  });

  it('Date рендериться без падіння (лінивий DateInput, `import(\'@mantine/dates\')`)', async () => {
    show({
      fields: [
        field({ code: 'REPORT_DATE', dataType: 'Date', value: '2026-01-15', label: { values: { en: 'Date' } } }),
      ],
    });

    // `DateInput` — окремий чанк; дочекатись, доки Suspense розв'яжеться і
    // поле з'явиться.
    await waitFor(() => expect(screen.queryByLabelText('Date')).not.toBeNull(), { timeout: 10_000 });
  });
});

/**
 * Lookup-поле шапки — повноцінний picker, не сире число (`4f167396` дав
 * `lookupRegistryDefId`; клієнт резолвить назву й вибір ТИМ САМИМ шляхом, що
 * `DocumentGrid.tsx`/`LookupCellEditor.ts` для Lookup-комірок сітки:
 * `GET /api/v1/registries` → код, тоді `GET /api/v1/registries/{code}/entries`
 * → записи, `entry.display` як підпис. Взаємодія з `Select` — той самий
 * прийом, що `ColumnEditor.registryLookup.test.tsx` (клік по полю відкриває
 * список, опції шукаються через `screen`, бо випадний список рендериться в
 * порталі поза деревом форми).
 */
describe('DocumentHeaderPanel: Lookup-поле — picker за довідником', () => {
  it('без Registry.View (ні глобального, ні з ролі на проєкт) — лише цілі документа, нейтральний текст без id і без банера', async () => {
    me.permissions = ['Document.View'];
    const registriesRequests: string[] = [];
    show({
      fields: [
        field({ code: 'UNIT', dataType: 'Lookup', value: 42, lookupRegistryDefId: 7, label: { values: { en: 'Unit' } } }),
      ],
      registries: { list: [registryDef({ id: 7, code: 'UNITS' })], entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] } },
    });
    const originalFetch = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('/api/v1/registries')) registriesRequests.push(String(input));
      return originalFetch(input, init);
    }));

    const input = (await screen.findByLabelText('Unit')) as HTMLInputElement;
    await waitFor(() => expect(input.value).toBe('⟦document.header.lookupNoAccess⟧'));

    // ⛔ Мутаційний доказ: прибери перевірку права - з'являться запити переліку довідників (403 у проді) і назва/id.
    expect(input.value).not.toContain('42');
    expect(input.readOnly).toBe(true);
    expect(input.disabled).toBe(false);
    expect(entriesRequests).toEqual([]);
    expect(registriesRequests.every((url) => url.endsWith(`&documentId=${String(DocumentId)}`))).toBe(true);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  // P-1201-VERIFY-LIVE (AC-1). Мутаційний доказ: прибери `useLookupTargetsSource` (завжди загальний перелік) — поле лишається
  // «немає доступу»; прибери `accessDocumentId` із запиту записів — третій рядок червоний.
  it('право з ролі на проєкт документа: цілі й записи — через документ, назва замість id, вибір працює', async () => {
    me.permissions = ['Document.View'];
    documentTargets.list = [registryDef({ id: 7, code: 'UNITS', isTemporal: true })];
    show({
      fields: [
        field({ code: 'UNIT', dataType: 'Lookup', value: 42, lookupRegistryDefId: 7, label: { values: { en: 'Unit' } } }),
      ],
      registries: { list: [], entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' }), registryEntry({ id: 43, display: 'Тонна' })] } },
    });

    await waitFor(() => expect(screen.getByRole<HTMLInputElement>('textbox', { name: 'Unit' }).value).toBe('Кілограм'));
    expect(entriesRequests).toHaveLength(1);
    expect(entriesRequests[0]?.query).toContain(`accessDocumentId=${String(DocumentId)}`);
    expect(entriesRequests[0]?.query).toContain('asOf=');
    fireEvent.click(screen.getByRole('textbox', { name: 'Unit' }));
    fireEvent.click(await screen.findByText('Тонна'));
    await waitFor(() => expect(screen.getByRole<HTMLInputElement>('textbox', { name: 'Unit' }).value).toBe('Тонна'));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  // ⛔ AN-108 / P2-04. Мутаційний доказ: прибери `staleTime` з `useQueries` шапки — спостерігач отримає дефолт
  // 30 с, і фокус-рефетч знову перекачуватиме довідник (до 50 тис. записів) на кожне повернення у вкладку.
  it('спостерігач записів довідника має ту саму 5-хвилинну свіжість, що й сітка', async () => {
    const client = show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: 42,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        list: [registryDef({ id: 7, code: 'UNITS' })],
        entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
      },
    });

    await waitFor(() => expect(entriesRequests).toHaveLength(1));

    const queries = client.getQueryCache().findAll({ queryKey: ['registries', 'entries', 'UNITS'] });
    const observers = queries.flatMap((query) => query.observers);
    expect(observers.length).toBeGreaterThan(0);
    for (const observer of observers) {
      expect(observer.options.staleTime).toBe(LookupEntriesStaleTimeMs);
    }
  });

  it('показує людську назву обраного запису, не сирий ValueRegistryEntryId', async () => {
    show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: 42,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        list: [registryDef({ id: 7, code: 'UNITS' })],
        entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
      },
    });

    const select = await screen.findByLabelText('Unit');

    // ⛔ Мутаційний доказ: поверни показ сирого `ValueRegistryEntryId`
    // замість резолву через довідник — і це порівняння почервоніє (`value`
    // знову стане `'42'`, не назвою запису).
    await waitFor(() => {
      expect((select as HTMLInputElement).value).toBe('Кілограм');
    });
  });

  it('вибір запису в picker надсилає числовий ValueRegistryEntryId у PATCH, не назву', async () => {
    show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: null,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        list: [registryDef({ id: 7, code: 'UNITS' })],
        entries: {
          UNITS: [
            registryEntry({ id: 42, display: 'Кілограм' }),
            registryEntry({ id: 43, display: 'Тонна' }),
          ],
        },
      },
    });

    const select = await screen.findByLabelText('Unit');

    // ⚠ Доки записи довідника не приїхали, поле вимкнене (`lookupPending`) —
    // клік по вимкненому `Select` не відкриває список, і `findByRole('option')`
    // нижче не знайшов би нічого ніколи.
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));

    fireEvent.click(select);
    fireEvent.click(await screen.findByRole('option', { name: 'Тонна' }));

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));

    // ⛔ Мутаційний доказ: надішли текст («Тонна») чи рядок замість числа —
    // цей рядок почервоніє.
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'UNIT', isEmpty: false, value: 43 }],
      baseVersion: HeaderVersion,
    });
  });

  it('обов\'язковий Lookup: повторний клік по обраному не очищає поле; необов\'язковий — очищає', async () => {
    // ⛔ Мутаційний доказ: прибери `allowDeselect={false}` — перший `expect` червоніє.
    const registries = {
      list: [registryDef({ id: 7, code: 'UNITS' })],
      entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
    };
    show({
      fields: [
        field({ code: 'REQ', dataType: 'Lookup', isRequired: true, value: 42, lookupRegistryDefId: 7, label: { values: { en: 'Req' } } }),
        field({ code: 'OPT', dataType: 'Lookup', headerFieldDefId: 2, value: 42, lookupRegistryDefId: 7, label: { values: { en: 'Opt' } } }),
      ],
      registries,
    });

    const required = await screen.findByLabelText(/^Req/);
    await waitFor(() => expect((required as HTMLInputElement).value).toBe('Кілограм'));
    fireEvent.click(required);
    fireEvent.click(await screen.findByRole('option', { name: 'Кілограм' }));
    expect((required as HTMLInputElement).value).toBe('Кілограм');

    const optional = screen.getByLabelText('Opt');
    await waitFor(() => expect((optional as HTMLInputElement).value).toBe('Кілограм'));
    expect(optional.closest('.mantine-InputWrapper-root')?.querySelector('[class*="CloseButton"], [class*="clearButton"]')).not.toBeNull();
    // ✎ integ-fx-grid-requests AC-6: повторний вибір чинного значення НЕ очищає й необов'язкове поле (Enter на підсвіченому) — лише хрестик.
    fireEvent.click(optional);
    fireEvent.click(await screen.findByRole('option', { name: 'Кілограм' }));
    expect((optional as HTMLInputElement).value).toBe('Кілограм');
    const clear = optional.closest('.mantine-InputWrapper-root')?.querySelector('[class*="CloseButton"], [class*="clearButton"]');
    fireEvent.click(clear as Element);
    await waitFor(() => expect((optional as HTMLInputElement).value).toBe(''));

    // Хрестик: у обов'язкового поля його немає (контроль — у необов'язкового він був би).
    const clearSelector = '[class*="CloseButton"], [class*="clearButton"]';
    expect(required.closest('.mantine-InputWrapper-root')?.querySelector(clearSelector)).toBeNull();
  });

  it('великий довідник: у списку не більше 50 пунктів і рядок про решту, пошук лишається по всьому переліку (C1-04)', async () => {
    // ⛔ Мутаційний доказ: прибери `limit` у `Select` поля Lookup — у DOM усі 60 пунктів, тест червоніє.
    const entries = Array.from({ length: 60 }, (_, index) =>
      registryEntry({ id: 1000 + index, display: `Location ${String(index).padStart(3, '0')}` }),
    );
    show({
      fields: [
        field({ code: 'LOC', dataType: 'Lookup', value: null, lookupRegistryDefId: 7, label: { values: { en: 'Location' } } }),
      ],
      registries: { list: [registryDef({ id: 7, code: 'LOCATIONS' })], entries: { LOCATIONS: entries } },
    });

    const select = await screen.findByLabelText('Location');
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));

    fireEvent.click(select);
    await screen.findByRole('option', { name: 'Location 000' });
    // 50 entries and a last line that says there are more.
    const options = screen.getAllByRole('option');
    expect(options).toHaveLength(51);
    expect(options.at(-1)?.textContent).toContain('common.listPart');

    // Пошук іде по ВСЬОМУ переліку, а не по показаних 50.
    fireEvent.change(select, { target: { value: 'Location 059' } });
    expect(await screen.findByRole('option', { name: 'Location 059' })).toBeTruthy();
  });

  it('запис видалено з довідника — не падає, показує словами, що назви немає (не номер, не порожньо)', async () => {
    show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: 999,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        // 999 навмисно відсутній серед записів — запис видалили з довідника.
        list: [registryDef({ id: 7, code: 'UNITS' })],
        entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
      },
    });

    const select = await screen.findByLabelText('Unit');

    // ⛔ Мутаційний доказ: показ порожнього поля замість ідентифікатора (той
    // самий фолбек, що `lookupCellDisplay` для READ-показу комірки сітки) —
    // або падіння рендера — цей рядок почервоніє.
    await waitFor(() => {
      expect((select as HTMLInputElement).value).toBe('⟦grid.nameUnknown⟧');
    });

    // Панель лишається робочою: рендер не впав, кнопка збереження є.
    expect(screen.queryByRole('button', { name: '⟦common.save⟧' })).not.toBeNull();
  });

  it('lookupRegistryDefId відсутній (null) — захисний фолбек: сире число текстовим полем', async () => {
    show({
      fields: [
        field({
          code: 'REF',
          dataType: 'Lookup',
          value: 42,
          lookupRegistryDefId: null,
          label: { values: { en: 'Ref' } },
        }),
      ],
    });

    const input = await screen.findByLabelText('Ref');
    expect((input as HTMLInputElement).value).toBe('42');
  });

  /*
   * ⛔ Дефект живого прогону (той самий PR, `GetRegistryEntriesHandler.cs`):
   * `GET …/entries` вимагав `asOf` БЕЗУМОВНО, і цей піцкер його не надсилав
   * НІКОЛИ — сервер відмовляв `422` для КОЖНОГО довідника, включно з
   * нетемпоральним (усі фікстури вище — `isTemporal: false` за замовчуванням
   * `registryDef()`, і саме тому жоден із попередніх тестів цього не ловив).
   * Два тести нижче — контраст: без `asOf` для нетемпорального (як і
   * раніше), з `asOf` — лише для темпорального.
   */
  it('нетемпоральний довідник (за замовчуванням) — запит БЕЗ query-параметра asOf', async () => {
    show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: null,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        list: [registryDef({ id: 7, code: 'UNITS', isTemporal: false })],
        entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
      },
    });

    await screen.findByLabelText('Unit');

    await waitFor(() => {
      expect(entriesRequests.some((r) => r.code === 'UNITS')).toBe(true);
    });

    const request = entriesRequests.find((r) => r.code === 'UNITS');
    expect(request?.query).toBeNull();
  });

  it('темпоральний довідник — запит несе asOf (сьогоднішня дата клієнта)', async () => {
    show({
      fields: [
        field({
          code: 'UNIT',
          dataType: 'Lookup',
          value: null,
          lookupRegistryDefId: 7,
          label: { values: { en: 'Unit' } },
        }),
      ],
      registries: {
        list: [registryDef({ id: 7, code: 'UNITS', isTemporal: true })],
        entries: { UNITS: [registryEntry({ id: 42, display: 'Кілограм' })] },
      },
    });

    await screen.findByLabelText('Unit');

    await waitFor(() => {
      expect(entriesRequests.some((r) => r.code === 'UNITS')).toBe(true);
    });

    const request = entriesRequests.find((r) => r.code === 'UNITS');
    const today = new Date();
    const expected = `asOf=${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`;

    // ⛔ Мутаційний доказ: прибери гейт `isTemporal` перед `asOf` у
    // `DocumentHeaderPanel.tsx` (лишити `null` завжди чи навпаки завжди
    // надсилати) — цей рядок почервоніє: query-параметр зникне або
    // з'явиться для нетемпорального тесту вище.
    expect(request?.query).toBe(expected);
  });

  /*
   * ✎ Permits (lookup-prm). Шапка типу дозволу `PRM_AIR` приховано в звичайному переліку, тож id → код іде через цілі
   * Lookup, а записи читаються У ВІКНІ документа: `?documentId=` без `asOf`. Список — рівно те, що віддав сервер
   * (активні й чинні у вікні проєкту), підпис — номер дозволу; Draft сервер не віддає, клієнт нічого не домислює.
   * Мутаційний доказ: прибери гілку `isPermitHeaderRegistry` у `DocumentHeaderPanel.tsx` — запит піде з `asOf`, без
   * `documentId`, і обидва тести нижче почервоніють.
   */
  it('шапка дозволу PRM_*: записи читаються з documentId у вікні документа, без asOf', async () => {
    show({
      fields: [
        field({ code: 'Permit', dataType: 'Lookup', value: null, lookupRegistryDefId: 77, label: { values: { en: 'Permit' } } }),
      ],
      registries: {
        list: [registryDef({ id: 77, code: 'PRM_AIR', isTemporal: true, kind: 'PermitHeader' })],
        entries: { PRM_AIR: [registryEntry({ id: 501, display: 'KZ79-0001' })] },
      },
    });

    await screen.findByLabelText('Permit');
    await waitFor(() => expect(entriesRequests.some((r) => r.code === 'PRM_AIR')).toBe(true));

    expect(entriesRequests.find((r) => r.code === 'PRM_AIR')?.query).toBe(`documentId=${String(DocumentId)}`);
  });

  it('шапка дозволу PRM_*: у списку лише номери, що віддав сервер, вибір зберігається числовим id', async () => {
    show({
      fields: [
        field({ code: 'Permit', dataType: 'Lookup', value: null, lookupRegistryDefId: 77, label: { values: { en: 'Permit' } } }),
      ],
      registries: {
        list: [registryDef({ id: 77, code: 'PRM_AIR', isTemporal: true, kind: 'PermitHeader' })],
        entries: { PRM_AIR: [registryEntry({ id: 501, display: 'KZ79-0001' })] },
      },
    });

    const select = await screen.findByLabelText('Permit');
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));

    fireEvent.click(select);
    expect(await screen.findAllByRole('option')).toHaveLength(1);
    fireEvent.click(await screen.findByRole('option', { name: 'KZ79-0001' }));
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(JSON.stringify(sent[0]?.body)).toContain('501');
  });

  /*
   * ✎ Групи типів (PRMG). Піклер групи - обʼєднання дозволів складу: записи читаються так само у вікні документа
   * (`?documentId=`), вид цілі - `kind` сервера (код `PRMG_` НЕ `PRM_`-префіксний, тож за префіксом піклер пішов би з
   * `asOf`). Підпис - «номер — тип»; однакові номер і тип (перевидані дозволи) розрізняє «(початок чинності)».
   * Мутаційний доказ: поверни розпізнавання за префіксом `PRM_` - запит піде з `asOf`, і перший тест почервоніє;
   * прибери `entryLabelsOf` у `DocumentHeaderPanel.tsx` - підпис лишиться голим номером, і другий почервоніє.
   */
  it('група PRMG_*: записи читаються з documentId у вікні документа, без asOf', async () => {
    show({
      fields: [
        field({ code: 'Permit', dataType: 'Lookup', value: null, lookupRegistryDefId: 91, label: { values: { en: 'Permit' } } }),
      ],
      registries: {
        list: [registryDef({ id: 91, code: 'PRMG_WATER', isTemporal: true, kind: 'PermitGroup' })],
        entries: { PRMG_WATER: [registryEntry({ id: 601, display: 'KZ10-0001', typeCode: 'WaterIntake', typeName: 'Water intake' })] },
      },
    });

    await screen.findByLabelText('Permit');
    await waitFor(() => expect(entriesRequests.some((r) => r.code === 'PRMG_WATER')).toBe(true));

    expect(entriesRequests.find((r) => r.code === 'PRMG_WATER')?.query).toBe(`documentId=${String(DocumentId)}`);
  });

  it('група PRMG_*: підпис «номер — тип», а однакові номер і тип розрізняє початок чинності', async () => {
    show({
      fields: [
        field({ code: 'Permit', dataType: 'Lookup', value: null, lookupRegistryDefId: 91, label: { values: { en: 'Permit' } } }),
      ],
      registries: {
        list: [registryDef({ id: 91, code: 'PRMG_WATER', isTemporal: true, kind: 'PermitGroup' })],
        entries: {
          PRMG_WATER: [
            registryEntry({ id: 601, display: 'KZ10-0001', typeCode: 'WaterIntake', typeName: 'Water intake', validFrom: '2025-01-01' }),
            registryEntry({ id: 602, display: 'KZ10-0001', typeCode: 'WaterIntake', typeName: 'Water intake', validFrom: '2026-01-01' }),
            registryEntry({ id: 603, display: 'KZ10-0001', typeCode: 'Discharge', typeName: 'Discharge', validFrom: '2026-01-01' }),
          ],
        },
      },
    });

    const select = await screen.findByLabelText('Permit');
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));

    fireEvent.click(select);
    expect(await screen.findByRole('option', { name: 'KZ10-0001 — Water intake (2025-01-01)' })).not.toBeNull();
    expect(screen.getByRole('option', { name: 'KZ10-0001 — Water intake (2026-01-01)' })).not.toBeNull();
    expect(screen.getByRole('option', { name: 'KZ10-0001 — Discharge' })).not.toBeNull();
  });
});

/**
 * ⛔ Аудит U13: змінена шапка — джерело незбережених змін для `UnsavedGuard`.
 * Доти перехід у меню зі зміненими полями шапки губив їх мовчки: сторож знав
 * лише сітку й гранти.
 */
describe('DocumentHeaderPanel: незбережені зміни (U13)', () => {
  function twoFields(): HeaderField[] {
    return [
      field({ code: 'A', dataType: 'String', value: 'стара', label: { values: { en: 'A' } } }),
      field({ code: 'B', dataType: 'String', value: 'інша', label: { values: { en: 'B' } } }),
    ];
  }

  it('зміна поля реєструє джерело; лічильник — кількість змінених полів', async () => {
    show({ fields: twoFields() });

    const a = await screen.findByLabelText('A');
    expect(hasUnsavedChanges()).toBe(false);

    fireEvent.change(a, { target: { value: 'нова' } });

    // ⛔ Мутаційний доказ: прибери `registerUnsavedSource` із панелі — тут червоне.
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));
    expect(unsavedCount()).toBe(1);

    fireEvent.change(await screen.findByLabelText('B'), { target: { value: 'ще' } });
    await waitFor(() => expect(unsavedCount()).toBe(2));

    // Повернення значення назад — поле більше не змінене.
    fireEvent.change(a, { target: { value: 'стара' } });
    await waitFor(() => expect(unsavedCount()).toBe(1));
  });

  it('flush (вихід через UnsavedGuard) зберігає змінені поля і знімає джерело', async () => {
    show({ fields: twoFields() });

    fireEvent.change(await screen.findByLabelText('A'), { target: { value: 'нова' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    await expect(flushUnsaved(5_000)).resolves.toBe(true);

    expect(sent).toHaveLength(1);
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'A', isEmpty: false, value: 'нова' }],
      baseVersion: HeaderVersion,
    });

    // ⛔ Мутаційний доказ: не знімати реєстрацію після збереження — тут червоне.
    await waitFor(() => expect(hasUnsavedChanges()).toBe(false));
  });

  it('flush, який сервер відхилив (422 на невалідне поле), — false, чернетка лишається', async () => {
    show({
      fields: [field({ code: 'QTY', dataType: 'Int', value: 5 })],
      patchResponse: {
        status: 422,
        body: { title: 'Unprocessable Entity', status: 422, errorCode: 'ECR-HDR-0422', detail: 'x' },
      },
    });

    const input = await screen.findByLabelText('Label');
    fireEvent.change(input, { target: { value: 'abc' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    // Відмова — `false`: сторож покаже діалог, а не піде мовчки.
    await expect(flushUnsaved(5_000)).resolves.toBe(false);
    expect(sent).toHaveLength(1);
    expect(hasUnsavedChanges()).toBe(true);
    expect((input as HTMLInputElement).value).toBe('abc');
  });

  it('збереження кнопкою знімає джерело', async () => {
    show({ fields: twoFields() });

    fireEvent.change(await screen.findByLabelText('A'), { target: { value: 'нова' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent).toHaveLength(1));
    await waitFor(() => expect(hasUnsavedChanges()).toBe(false));
  });

  it('скасування знімає джерело і повертає значення сервера', async () => {
    show({ fields: twoFields() });

    const a = await screen.findByLabelText('A');
    fireEvent.change(a, { target: { value: 'нова' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.cancel⟧' }));

    await waitFor(() => expect(hasUnsavedChanges()).toBe(false));
    expect((a as HTMLInputElement).value).toBe('стара');
  });

  it('розмонтування знімає джерело', async () => {
    show({ fields: twoFields() });

    fireEvent.change(await screen.findByLabelText('A'), { target: { value: 'нова' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    cleanup();

    expect(hasUnsavedChanges()).toBe(false);
  });

  it('закриття вкладки зі зміненою шапкою — рідне питання браузера; без змін — ні', async () => {
    show({ fields: twoFields() });

    const a = await screen.findByLabelText('A');
    const clean = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(clean);
    expect(clean.defaultPrevented).toBe(false);

    fireEvent.change(a, { target: { value: 'нова' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    const dirtyEvent = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(dirtyEvent);
    expect(dirtyEvent.defaultPrevented).toBe(true);
  });

  it('перезапит НЕ затирає змінену чернетку, і збереження несе версію, на якій правили', async () => {
    const fields = twoFields();
    const client = show({ fields });

    const a = await screen.findByLabelText('A');
    fireEvent.change(a, { target: { value: 'моя' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));

    // Хтось інший змінив поле — фоновий перезапит приносить нове значення.
    fields[0] = { ...fields[0]!, value: 'чужа' };
    await client.invalidateQueries({ queryKey: ['document-header', DocumentId] });
    await waitFor(() => expect(headerGets.count).toBe(2));

    // ⛔ Мутаційний доказ: наповнювати чернетку КОЖНОЮ відповіддю — тут червоне.
    expect((a as HTMLInputElement).value).toBe('моя');
    expect(hasUnsavedChanges()).toBe(true);

    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'A', isEmpty: false, value: 'моя' }],
      baseVersion: HeaderVersion,
    });
  });

  it('незмінена чернетка йде за перезапитом і не вважається зміненою', async () => {
    const fields = twoFields();
    const client = show({ fields });

    const a = await screen.findByLabelText('A');

    fields[0] = { ...fields[0]!, value: 'чужа' };
    await client.invalidateQueries({ queryKey: ['document-header', DocumentId] });

    // ⛔ Доти поле лишалось «стара» і ставало «зміненим» проти нової відповіді —
    // «Зберегти» мовчки повернуло б чуже значення назад.
    await waitFor(() => expect((a as HTMLInputElement).value).toBe('чужа'));
    expect(hasUnsavedChanges()).toBe(false);
    expect((await screen.findByRole('button', { name: '⟦common.save⟧' })).hasAttribute('disabled')).toBe(true);
  });
});

describe('DocumentHeaderPanel: поле Unit (R-01)', () => {
  /**
   * ⛔ Живцем на стенді: поле одиниці шапки було текстовим полем — `kg`
   * набрати можна, а сервер відмовляв «expects the identifier». Тепер це
   * вибір зі списку одиниць за кодом, а в PATCH іде ідентифікатор.
   */
  it('показує код обраної одиниці і шле в PATCH її ідентифікатор, а не код', async () => {
    show({
      fields: [field({ code: 'HUNIT', dataType: 'Unit', value: 21, label: { values: { en: 'Header unit' } } })],
    });

    const select = await screen.findByLabelText('Header unit');
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));
    expect((select as HTMLInputElement).value).toBe('kg (⟦units.dim.Mass⟧)');

    fireEvent.click(select);
    fireEvent.click(await screen.findByRole('option', { name: 't (⟦units.dim.Mass⟧)' }));
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'HUNIT', isEmpty: false, value: 22 }],
      baseVersion: HeaderVersion,
    });
  });
});

/**
 * T7-01: поле `Date` після перезавантаження було ПОРОЖНІМ, хоча значення в базі є. Сервер віддає
 * `DateTime` шапки як `2026-10-07T00:00:00` (`HeaderValueMapping.ToRuleValue` → System.Text.Json),
 * а `parseDateOnly` приймав лише `yyyy-MM-dd`.
 *
 * ⚠ Пояс тут — пояс машини (у потоці `vmThreads` його не задати). Три пояси (Kyiv, Pago_Pago,
 * Kiritimati) для самого розбору — `shared/format/__tests__/dateOnly.zones.test.ts`; цей файл руками
 * прогнано з `TZ=` кожного з них (2026-10-05, зелено).
 * Мутаційний доказ (руками, 2026-10-05): строгий `yyyy-MM-dd` у `parseDateOnly` → червоні
 * «поле заповнене» і «повторне збереження».
 */
describe('DocumentHeaderPanel: дата шапки з сервера (T7-01)', () => {
  async function dateInput(): Promise<HTMLInputElement> {
    await waitFor(() => expect(screen.queryByLabelText('Date')).not.toBeNull(), { timeout: 10_000 });

    return screen.getByLabelText('Date') as HTMLInputElement;
  }

  it('2026-10-07T00:00:00 з сервера — поле заповнене тим самим днем', async () => {
    show({
      fields: [field({ code: 'REPORT_DATE', dataType: 'Date', value: '2026-10-07T00:00:00', label: { values: { en: 'Date' } } })],
    });

    await waitFor(async () => expect((await dateInput()).value).toBe('2026-10-07'));
    expect((await screen.findByRole('button', { name: '⟦common.save⟧' })).hasAttribute('disabled')).toBe(true);
  });

  it('повторне збереження шапки НЕ стирає дату: у PATCH лише змінене поле, поле дати лишається заповненим', async () => {
    show({
      fields: [
        field({ code: 'NOTE', dataType: 'String', value: 'стара' }),
        field({
          code: 'REPORT_DATE',
          dataType: 'Date',
          headerFieldDefId: 2,
          value: '2026-10-07T00:00:00',
          label: { values: { en: 'Date' } },
        }),
      ],
    });

    await waitFor(async () => expect((await dateInput()).value).toBe('2026-10-07'));

    fireEvent.change(await screen.findByLabelText('Label'), { target: { value: 'нова' } });
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'NOTE', isEmpty: false, value: 'нова' }],
      baseVersion: HeaderVersion,
    });
    await waitFor(async () => expect((await dateInput()).value).toBe('2026-10-07'));
  });

  it('той самий день, введений знову, — не зміна; інший день іде в PATCH як yyyy-MM-dd', async () => {
    show({
      fields: [field({ code: 'REPORT_DATE', dataType: 'Date', value: '2026-10-07T00:00:00', label: { values: { en: 'Date' } } })],
    });

    const input = await dateInput();
    await waitFor(() => expect(input.value).toBe('2026-10-07'));

    fireEvent.change(input, { target: { value: '2026-10-08' } });
    await waitFor(async () =>
      expect((await screen.findByRole('button', { name: '⟦common.save⟧' })).hasAttribute('disabled')).toBe(false),
    );

    // ⛔ Мутаційний доказ (руками, 2026-10-05): `sameCellValue` замість `sameDateValue` для `Date` —
    // `2026-10-07` проти `2026-10-07T00:00:00` лишає шапку «зміненою», і цей рядок червоніє.
    fireEvent.change(input, { target: { value: '2026-10-07' } });
    await waitFor(async () =>
      expect((await screen.findByRole('button', { name: '⟦common.save⟧' })).hasAttribute('disabled')).toBe(true),
    );

    fireEvent.change(input, { target: { value: '2026-10-08' } });
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));
    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'REPORT_DATE', isEmpty: false, value: '2026-10-08' }],
      baseVersion: HeaderVersion,
    });
  });

  it('значення з часом чи поясом — поле порожнє (не обрізане до дня), і збереження іншого поля його НЕ стирає', async () => {
    show({
      fields: [
        field({ code: 'NOTE', dataType: 'String', value: 'стара' }),
        field({
          code: 'REPORT_DATE',
          dataType: 'Date',
          headerFieldDefId: 2,
          value: '2026-10-07T10:30:00Z',
          label: { values: { en: 'Date' } },
        }),
      ],
    });

    expect((await dateInput()).value).toBe('');

    fireEvent.change(await screen.findByLabelText('Label'), { target: { value: 'нова' } });
    fireEvent.click(await screen.findByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'NOTE', isEmpty: false, value: 'нова' }],
      baseVersion: HeaderVersion,
    });
  });
});

describe('DocumentHeaderPanel: дата, набрана руками (A1-02)', () => {
  afterEach(() => {
    ui.language = null;
  });

  async function dateInput(): Promise<HTMLInputElement> {
    await waitFor(() => expect(screen.queryByLabelText('Date')).not.toBeNull(), { timeout: 10_000 });

    return screen.getByLabelText('Date') as HTMLInputElement;
  }

  async function saveButton(): Promise<HTMLElement> {
    return screen.findByRole('button', { name: '⟦common.save⟧' });
  }

  it.each(['ru', 'kz'])('%s: «05.10.2026» іде в PATCH як 2026-10-05 (5 жовтня), а не 2026-05-10', async (language) => {
    ui.language = language;
    show({
      fields: [field({ code: 'REPORT_DATE', dataType: 'Date', value: '2026-10-07T00:00:00', label: { values: { en: 'Date' } } })],
    });

    const input = await dateInput();
    await waitFor(() => expect(input.value).toBe('2026-10-07'));

    fireEvent.focus(input);
    fireEvent.change(input, { target: { value: '05.10.2026' } });
    fireEvent.blur(input);
    fireEvent.click(await saveButton());

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [{ code: 'REPORT_DATE', isEmpty: false, value: '2026-10-05' }],
      baseVersion: HeaderVersion,
    });
  });

  it('«2026-13-45» — відмова під полем, текст лишається, «Зберегти» вимкнене; виправлена дата зберігається', async () => {
    ui.language = 'ru';
    show({
      fields: [
        field({ code: 'NOTE', dataType: 'String', value: 'стара' }),
        field({
          code: 'REPORT_DATE',
          dataType: 'Date',
          headerFieldDefId: 2,
          value: '2026-10-07T00:00:00',
          label: { values: { en: 'Date' } },
        }),
      ],
    });

    const input = await dateInput();
    await waitFor(() => expect(input.value).toBe('2026-10-07'));

    fireEvent.change(await screen.findByLabelText('Label'), { target: { value: 'нова' } });
    fireEvent.focus(input);
    fireEvent.change(input, { target: { value: '2026-13-45' } });
    fireEvent.blur(input);

    // ⛔ Без строгого розбору тут було б 2027-02-14 у PATCH; без вимкненої кнопки — стара дата поруч із відмовою.
    expect(await screen.findByText('⟦dates.invalid (value=2026-13-45)⟧')).toBeTruthy();
    expect(input.value).toBe('2026-13-45');
    await waitFor(async () => expect((await saveButton()).hasAttribute('disabled')).toBe(true));

    fireEvent.focus(input);
    fireEvent.change(input, { target: { value: '06.10.2026' } });
    fireEvent.blur(input);
    await waitFor(async () => expect((await saveButton()).hasAttribute('disabled')).toBe(false));
    fireEvent.click(await saveButton());

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({
      fields: [
        { code: 'NOTE', isEmpty: false, value: 'нова' },
        { code: 'REPORT_DATE', isEmpty: false, value: '2026-10-06' },
      ],
      baseVersion: HeaderVersion,
    });
  });
});
