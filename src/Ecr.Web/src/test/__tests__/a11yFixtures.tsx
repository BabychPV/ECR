import { vi, beforeEach, afterEach } from 'vitest';
import type { JSX, ReactNode } from 'react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { act } from '@testing-library/react';
import { mantineProviderProps } from '@/shared/theme/provider';
import { readSeedEnCatalog } from '@/test/seedSql';
import { withForms } from '@/shared/i18n';
import { yearFixtureFor } from '@/features/calcResults/__tests__/fixture';

/**
 * Спільні прилади для розбитого набору перевірки доступності (`ФВ-14.16`,
 * `D-127`, `Q-270`).
 *
 * ⛔ Один файл `accessibility.a11y.test.tsx` (24 маршрути × 2 схеми) виносив
 * усі перевірки в один послідовний прогін Vitest — Vitest не розпаралелює
 * `it.each` усередині ОДНОГО файлу, лише файли між собою. Замір 2026-09-11
 * (baseline) показав ХХ с на повний послідовний прогін; після розбиття на
 * чотири файли (по шість маршрутів) із `maxWorkers: 2` — ХХ с (див.
 * `vitest.a11y.config.ts` і Q-270 для точних чисел).
 *
 * ⛔ Це не рерайт перевірки: тіла тестів (рендер, `findViolations`,
 * `findKeyLikeText`, пороги) лишаються дослівно тими самими в кожному з
 * чотирьох файлів — сюди винесено лише спільні приладдя (обгортка,
 * заглушка мережі, каталог рядків, профіль прав), щоб чотири копії не
 * розійшлися одна з одною з часом. Перелік маршрутів і власне тіло `it.each`
 * лишаються в кожному файлі — це і є межа «спільне приладдя» / «що саме
 * перевіряється».
 *
 * ⛔ **Провайдер береться з `mantineProviderProps`, а не збирається тут.** До
 * цього він збирався: `<MantineProvider theme={theme}>`. Коли `UI-01` додав
 * `cssVariablesResolver`, той дійшов лише до `App.tsx` — і два з семи гейтів
 * почали проганяти застосунок на дефолтних змінних Mantine, тобто перевіряти
 * те, чого на екрані немає. Розбіжність прибрано за побудовою: новий проп
 * провайдера фізично потрапляє в обидва місця.
 */
export function Shell({
  children,
  colorScheme,
  client = createScanClient(),
}: {
  children: ReactNode;
  colorScheme: 'light' | 'dark';

  /** Переданий ззовні — щоб тест міг дочекатися запитів ({@link settleQueries}). */
  client?: QueryClient;
}): JSX.Element {
  return (
    <MantineProvider {...mantineProviderProps} forceColorScheme={colorScheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

/**
 * Та сама оболонка для сторінки, яка живе на маршруті З ПАРАМЕТРОМ (`UI-09`).
 *
 * ⛔ Доповнення, а не заміна {@link Shell}: двадцять три сторінки набору
 * читають лише `useSearchParams`/нічого і чудово скануються під голим
 * `MemoryRouter` на `/`. Картка шаблону — перша, чий зміст ЦІЛКОМ залежить від
 * `useParams().id`: без збігу маршруту `id` там `undefined`, запит вимкнено
 * (`useTemplateCard`), і axe сканував би вічний скелет — тобто сторінку без
 * того, заради чого вона існує. Це той самий відмовний режим, що вже описаний
 * тут для порожніх фікстур (`DocumentSliceFixture`), лише з боку адреси.
 *
 * ⚠ Вкласти `MemoryRouter` у `Shell` НЕ можна: React Router кидає «You cannot
 * render a <Router> inside another <Router>». Тому це окрема оболонка з
 * власним маршрутизатором, а не обгортка поверх наявної.
 */
export function RouteShell({
  children,
  colorScheme,
  path,
  entry,
  client = createScanClient(),
}: {
  children: ReactNode;
  colorScheme: 'light' | 'dark';

  /** Шаблон маршруту, як він оголошений у реєстрі (`/admin/templates/:id`). */
  path: string;

  /** Конкретна адреса, на якій сторінка рендериться. */
  entry: string;

  /** Див. той самий проп у {@link Shell}. */
  client?: QueryClient;
}): JSX.Element {
  return (
    <MantineProvider {...mantineProviderProps} forceColorScheme={colorScheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <Routes>
            <Route path={path} element={children} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

/**
 * Маршрут із параметром: шаблон, конкретна адреса й ознака, що сторінка
 * показує ДАНІ, а не скелет.
 *
 * ⛔ `content` обов'язковий, а не «за бажанням»: саме його відсутність і
 * дозволила сліпій плямі прожити. Під голим `Shell` сторінки з параметром
 * сканувалися як скелет або `EmptyState`, і жоден тест цього не помічав, бо
 * «axe не знайшов порушень» однаково правдиве і для порожнього екрана.
 */
export interface ParamRoute {
  /** Шаблон, як у `app/routes.ts` (`/admin/registries/:code/definition`). */
  readonly path: string;

  /** Конкретна адреса (`/admin/registries/FUEL/definition`). */
  readonly entry: string;

  /** Чекає характерний елемент, який малюється лише з даними; кидає, якщо його немає. */
  readonly content: () => Promise<unknown>;
}

/**
 * Оболонка для рядка набору: {@link RouteShell} для маршруту з параметром,
 * {@link Shell} — для решти.
 */
export function ScanShell({
  children,
  colorScheme,
  client,
  route,
}: {
  children: ReactNode;
  colorScheme: 'light' | 'dark';
  client: QueryClient;
  route: ParamRoute | undefined;
}): JSX.Element {
  return route === undefined ? (
    <Shell colorScheme={colorScheme} client={client}>
      {children}
    </Shell>
  ) : (
    <RouteShell colorScheme={colorScheme} client={client} path={route.path} entry={route.entry}>
      {children}
    </RouteShell>
  );
}

/**
 * Чекає, доки сторінка покаже дані: спершу характерний елемент маршруту з
 * параметром (якщо є), потім тишу запитів ({@link settleQueries}).
 */
export async function settlePage(client: QueryClient, route: ParamRoute | undefined): Promise<void> {
  if (route !== undefined) await route.content();

  await settleQueries(client);
}

/** `QueryClient` для сканування — той самий, що раніше створювався в оболонці. */
export function createScanClient(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false } } });
}

/** Скільки поспіль «тихих» макрозадач вважати сталим станом. */
const QuietTicks = 3;

/**
 * Чекає, доки сторінка перестане вантажити дані: нуль запитів і мутацій у
 * польоті {@link QuietTicks} макрозадачі поспіль (`ФВ-14.9`).
 *
 * ⛔ Без цього сторож ключів сканував DOM СИНХРОННО одразу після `render`, коли
 * жоден запит ще не повернувся. Сліпою плямою було все, що малюється після
 * відповіді: елементи під правом (`can(session.data, …)` — `/api/v1/me` ще
 * летить, тож `false`) і весь вміст під `AsyncBoundary` (скелет замість даних).
 * Виміряно на конструкторі довідника: з чотирьох неіснуючих ключів сторож
 * бачив лише той, що стояв у шапці БЕЗ умови; ключ під `mayEdit` у шапці і
 * обидва у переліку вкладок (з умовою і без) проходили.
 *
 * ⚠ «Поспіль», а не «один раз нуль»: запит, увімкнений відповіддю іншого
 * (`enabled: a.data !== undefined`), стартує в ефекті ПІСЛЯ рендера — між
 * ними є мить, коли в польоті нічого немає.
 *
 * ⚠ За межею часу — падіння з переліком завислих ключів, а не тихе
 * сканування: перевірка напівзавантаженої сторінки виглядала б повною і не
 * була б нею.
 */
export async function settleQueries(client: QueryClient, timeoutMs = 10_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let quiet = 0;

  while (quiet < QuietTicks) {
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    quiet = client.isFetching() === 0 && client.isMutating() === 0 ? quiet + 1 : 0;

    if (quiet < QuietTicks && Date.now() > deadline) {
      const pending = client
        .getQueryCache()
        .findAll({ fetchStatus: 'fetching' })
        .map((query) => JSON.stringify(query.queryKey));
      throw new Error(`Запити не вщухли за ${timeoutMs} мс: ${pending.join(', ')}`);
    }
  }
}

/**
 * Яку(і) схему(и) проганяти (`W4.3`).
 *
 * ⛔ `ECR_A11Y_THEME` — ЄДИНЕ джерело: без нього (локальний прогін)
 * проганяються ОБИДВІ схеми в одному виклику Vitest, з ним (CI-матриця,
 * `.github/workflows/ci.yml`, джоба `a11y`) — рівно ОДНА.
 */
const RequestedTheme = process.env['ECR_A11Y_THEME'];
export const Themes: readonly ('light' | 'dark')[] =
  RequestedTheme === 'light' || RequestedTheme === 'dark' ? [RequestedTheme] : ['light', 'dark'];

/**
 * СПРАВЖНІЙ каталог рядків із `09-seed.sql` (незмінно з попереднього єдиного
 * файлу — див. коментар там-таки в git-історії).
 */
function seededStrings(): Record<string, string> {
  // Лише en-каталог (порції #UiEn): секції «змінені тексти»/«прибрані ключі» мають
  // той самий вигляд рядка і несуть старі значення та видалені ключі.
  const block = readSeedEnCatalog();

  const strings: Record<string, string> = {};
  for (const row of block.matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'([^']*)'/g)) {
    strings[row[1] ?? ''] = row[2] ?? '';
  }

  return strings;
}

export const Catalog = seededStrings();

/**
 * The text of the catalogue as `t()` puts it together, for a test that replaces `t()`: the word beside a number has its forms in the text
 * (F412), and a copy of the replacement in a test showed them raw.
 */
export function catalogText(key: string, params: Record<string, string | number> = {}): string {
  return withForms(Catalog[key] ?? `⟦${key}⟧`, params, 'en').replace(/\{(\w+)\}/g, (match, name: string) =>
    name in params ? String(params[name]) : match,
  );
}

/** Профіль `/me` для сканування — ПОВНИЙ каталог прав, а не порожній масив. */
export const FullAccessPermissions: readonly string[] = [
  'Template.View',
  'Template.Edit',
  'Template.Publish',
  'Registry.View',
  'Registry.EditData',
  'Registry.EditDefinition',
  'Registry.Publish',
  'Document.View',
  'Document.Create',
  'Document.Delete',
  'Document.Import',
  'Document.Export',
  'Document.Reopen',
  'Project.Manage',
  'Period.Configure',
  'Period.Reopen',
  'Calculation.View',
  'Calculation.EditFormula',
  'Calculation.EditConstant',
  'Calculation.EditRule',
  'Calculation.Publish',
  'Calculation.Recalculate',
  'Report.ViewRegulatory',
  'Integration.View',
  'Integration.Manage',
  'Integration.EditSchedule',
  'Security.ManageUsers',
  'Security.ManageRoles',
  'Security.ViewAudit',
  'Security.Simulate',
  'System.ViewHealth',
  'System.RunJob',
  'System.ManageLocalization',
];

/**
 * Непорожній зріз таблиці — КОМІРКИ, а не порожня сітка (`ФВ-14.16`).
 *
 * ⛔ До цього тут повертався `{ columns: [], rows: [] }`, і це була сліпа
 * пляма гейта, а не економія: `DocumentGrid` на порожньому зрізі показує
 * порожній стан (`emptiness.ts`) і НЕ рендерить жодної комірки. Тобто гейт
 * доступності проганявся над сторінкою документа, де самого документа немає —
 * і клас дефектів «комірка виглядає не так» був для нього невидимий за
 * побудовою. Виміряний дефект темної теми (текст `rgba(0,0,0,0.87)` на фоні
 * `#242424`, 1.35:1) проїхав саме тут.
 *
 * ⚠ Зріз навмисно містить ЧОТИРИ різні стани комірки одночасно: звичайну
 * редаговану (`C1`/`r1`), обчислену (`C2` — `CalculatedCell` у
 * `cellPermissions`), readonly-колонку (`C3`) і осиротілий рядок (`r2`). Один
 * рядок «щоб було» перевіряв би лише найпростіший випадок, а дефект жив саме
 * у різниці між станами.
 *
 * ⚠ Контраст axe в jsdom НЕ рахує (`test/a11y.ts`: правило `color-contrast`
 * потребує `<canvas>`), тому гейтом саме на контраст лишається
 * `features/grid/__tests__/gridCellContrast.test.ts`. Цей зріз закриває іншу
 * половину: усе, що axe таки вміє — імена, ролі, `aria-*`, заголовки
 * таблиці, — тепер має на чому спрацювати.
 */
export const DocumentSliceFixture = {
  cellConfirmations: {} as Record<string, string>,
  cellPermissions: { 'r1:C2': 'CalculatedCell', 'r2:C2': 'CalculatedCell' },
  periodKey: 202601,
  tableInstanceId: 1,
  columns: [
    {
      code: 'C1',
      dataType: 'Decimal',
      defaultValue: null,
      displayFormat: null,
      header: 'Fuel burned',
      id: 1,
      isReadOnly: false,
      isRequired: false,
      isRequiredByMethodology: false,
      lookupRegistryDefId: null,
      ordinal: 0,
      unitId: null,
      unitSymbol: 't',
    },
    {
      code: 'C2',
      dataType: 'Decimal',
      defaultValue: null,
      displayFormat: null,
      header: 'Emissions',
      id: 2,
      isReadOnly: false,
      isRequired: false,
      isRequiredByMethodology: false,
      lookupRegistryDefId: null,
      ordinal: 1,
      unitId: null,
      unitSymbol: 't',
    },
    {
      code: 'C3',
      dataType: 'String',
      defaultValue: null,
      displayFormat: null,
      header: 'Source',
      id: 3,
      isReadOnly: true,
      isRequired: false,
      isRequiredByMethodology: false,
      lookupRegistryDefId: null,
      ordinal: 2,
      unitId: null,
      unitSymbol: null,
    },
  ],
  rows: [
    {
      cells: { C1: 182.5, C2: 365, C3: 'Boiler A' },
      isOrphaned: false,
      label: null,
      ordinal: 0,
      rowKey: 'r1',
      rowKind: 'Item',
      rowVersion: 'v1',
    },
    {
      cells: { C1: 12, C2: 24, C3: 'Boiler B' },
      isOrphaned: true,
      label: null,
      ordinal: 1,
      rowKey: 'r2',
      rowKind: 'Item',
      rowVersion: 'v1',
    },
  ],
};

/** Один непорожній документ для `DocumentPage` (`ФВ-14.16`). */
export const DocumentTableFixture = {
  allowsDynamicRows: false,
  maxDynamicRows: null as number | null,
  sheetCode: 'GEN',
  sheetDefId: 1,
  sheetNameL10n: { values: { en: 'General' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 1,
  tableNameL10n: { values: { en: 'Table 1' } },
  tableOrdinal: 0,
};

/**
 * Заповненість таблиць документа (`BE-10`) — НЕ порожня і НЕ однорідна.
 *
 * ⛔ Порожній масив дав би на екрані «0 / 0» і жодної крапки помилки: гейт
 * доступності сканував би панель без того, заради чого вона існує. Два рядки
 * навмисно різні — одна таблиця заповнена без помилок, друга заповнена
 * частково й має дві, тобто `summarize()` дає «1 / 2» РАЗОМ із крапкою.
 *
 * ⚠ `errorCount` не `null` у жодному рядку саме тому, що `null` означає «не
 * перевіряли», і тоді `hasErrors` теж `null` — крапка не малюється зовсім.
 */
export const DocumentTableStatusFixture = [
  { errorCount: 0, filledCells: 4, inputCells: 4, sheetCode: 'GEN', tableDefId: 1, warningCount: 0 },
  { errorCount: 2, filledCells: 1, inputCells: 6, sheetCode: 'GEN', tableDefId: 2, warningCount: 1 },
];

/**
 * Кампанія по документах (✎ campaign-attention, макет ★) — НЕоднорідна: два проєкти, рядки різних класів,
 * відхилений аркуш (тон `danger`), документ без права відкрити («No access»), обрізаний перелік імен і наступна
 * сторінка (`nextCursor`) — гейт сканує екран з усіма його станами, а не порожній.
 */
export const CampaignDocumentsFixture = {
  periodKey: 202601,
  atRiskDays: 3,
  totals: {
    projects: 2,
    documents: 6,
    draft: 2,
    submitted: 1,
    rejected: 1,
    approved: 2,
    sheetsTotal: 20,
    sheetsDraft: 5,
    sheetsSubmitted: 3,
    sheetsRejected: 1,
    sheetsApproved: 10,
    sheetsWaived: 1,
    overdue: 1,
    atRisk: 1,
    inProgress: 2,
    done: 2,
    attention: 3,
    rework: 1,
    onTrack: 1,
  },
  nextDeadline: { lastDay: '2026-02-15', daysLeft: 2, projectCodes: ['P-02'], documents: 2 },
  projects: [
    {
      projectId: 1,
      projectCode: '10000',
      nameL10n: { values: { en: 'North plant' } },
      documents: 3,
      approved: 1,
      overdue: 1,
      atRisk: 0,
      attention: 2,
      lastDay: '2026-02-10',
      daysLeft: -3,
      windowLastDay: '2027-02-14',
      ownerName: 'Owner One',
    },
    {
      projectId: 2,
      projectCode: 'P-02',
      nameL10n: { values: { en: 'South plant' } },
      documents: 3,
      approved: 1,
      overdue: 0,
      atRisk: 1,
      attention: 1,
      lastDay: '2026-02-15',
      daysLeft: 2,
      windowLastDay: '2027-02-14',
      ownerName: null,
    },
  ],
  items: [
    {
      documentId: 11,
      documentCode: 'DOC-11',
      nameL10n: { values: { en: 'Emissions report' } },
      templateId: 5,
      templateNameL10n: { values: { en: 'Emissions' } },
      projectId: 1,
      projectCode: '10000',
      state: 'Draft',
      draft: 3,
      submitted: 0,
      rejected: 0,
      approved: 1,
      waived: 0,
      returned: 1,
      progress: 'Overdue',
      attention: 'Overdue',
      lastDay: '2026-02-10',
      daysLeft: -3,
      ownLastDay: false,
      waitingSince: null,
      waitingDays: null,
      nextStep: { actor: 'DataEntry', names: ['Data Entry One'], namesTruncated: false },
      canOpen: true,
    },
    {
      documentId: 21,
      documentCode: 'DOC-21',
      nameL10n: { values: { en: 'Water report' } },
      templateId: 6,
      templateNameL10n: { values: { en: 'Water' } },
      projectId: 2,
      projectCode: 'P-02',
      state: 'Submitted',
      draft: 0,
      submitted: 3,
      rejected: 0,
      approved: 2,
      waived: 0,
      returned: 0,
      progress: 'AtRisk',
      attention: 'AtRisk',
      lastDay: '2026-02-12',
      daysLeft: 1,
      ownLastDay: true,
      waitingSince: '2026-02-05',
      waitingDays: 8,
      nextStep: { actor: 'Approver', names: ['A One', 'A Two', 'A Three', 'A Four', 'A Five'], namesTruncated: true },
      canOpen: false,
    },
    {
      documentId: 12,
      documentCode: 'DOC-12',
      nameL10n: { values: { en: 'Waste report' } },
      templateId: 5,
      templateNameL10n: { values: { en: 'Emissions' } },
      projectId: 1,
      projectCode: '10000',
      state: 'Rejected',
      draft: 1,
      submitted: 0,
      rejected: 1,
      approved: 2,
      waived: 1,
      returned: 0,
      progress: 'InProgress',
      attention: 'Rework',
      lastDay: '2026-02-10',
      daysLeft: -3,
      ownLastDay: false,
      waitingSince: null,
      waitingDays: null,
      nextStep: { actor: 'DataEntry', names: ['Data Entry One'], namesTruncated: false },
      canOpen: true,
    },
  ],
  matching: 4,
  nextCursor: 'next',
  filterApplied: true,
};

/** Назва довідника в описі (`/registries/<code>/definition`) — те, на що чекає тест. */
export const RegistryDefinitionName = 'Fuel types';

/**
 * Чернетка опису довідника (`BE-24` крок 2) — НЕ `draft: null`.
 *
 * ⛔ Порожня відповідь сховала б від сканера рівно те, що крок 2 додав на цей
 * екран: смугу «є незбережена чернетка» (жива область `role="alert"`), кнопки
 * публікації й скасування та поле причини. Гейт `a11y` сканував би сторінку в
 * стані, у якому ці вузли не малюються взагалі, — і мовчав би про них назавжди
 * (той самий відмовний режим, що вже описаний тут для `TemplateStructureFixture`).
 *
 * ⚠ Одне НОВЕ поле (`id: null`) і порожні правила: цього досить, щоб форма
 * вважалася повною (`isFieldComplete`), а кнопка збереження — доступною.
 */
export const RegistryDefinitionDraftFixture = {
  definitionVersion: 1,
  draft: {
    baseDefinitionVersion: 1,
    fields: [
      {
        id: null,
        code: 'GRADE',
        nameL10n: { values: { en: 'Grade' } },
        dataType: 'String',
        ordinal: 1,
        isRequired: false,
        isKey: false,
        lookupRegistryDefId: null,
        unitId: null,
      },
    ],
    rules: [],
    reason: 'grade added for the 2026 reporting form',
    updatedAt: '2026-09-21T08:30:00Z',
    updatedByUserId: 0,
    rowVersion: 'AQID+f/9Ng==',
  },
};

/**
 * Структура версії шаблону: один аркуш з однією таблицею (`/admin/templates/:id/versions/:versionId`).
 *
 * ⛔ Не порожня — див. коментар біля відповіді в {@link emptyBodyFor}. Таблиця
 * без колонок і рядків навмисно: аркуш уже дає перелік (акордеон), а повна
 * таблиця потягла б редактори колонок, яких цей скан не стосується.
 */
export const TemplateStructureFixture = {
  groupRules: [],
  isEditable: true,
  presentationRevision: 3,
  templateVersionId: 1,
  sheets: [
    {
      code: 'GEN',
      id: 1,
      isMandatory: true,
      isVisible: true,
      nameL10n: { values: { en: 'General sheet' } },
      ordinal: 0,
      sheetGroup: null,
      tables: [
        {
          code: 'T1',
          columns: [],
          id: 1,
          layoutKind: 'Static',
          maxDynamicRows: null,
          nameL10n: { values: { en: 'Fuel balance' } },
          ordinal: 0,
          rowMode: 'Fixed',
          rows: [],
        },
      ],
    },
  ],
};

/** Перелік версій шаблону (`/templates/<id>/versions`) — одна чернетка з `id` 1. */
export const TemplateVersionListFixture = {
  items: [
    {
      clonedFromVersionId: null,
      id: 1,
      presentationRevision: 3,
      publishedAt: null,
      status: 'Draft',
      version: '1.0',
    },
  ],
  nextCursor: null,
};

/** Зв'язки таблиць версії (`/template-versions/<id>/relations`) — один активний. */
export const TableRelationsFixture = {
  isEditable: true,
  relations: [
    {
      code: 'ROLLUP-T1',
      id: 1,
      isActive: true,
      mapJson: null,
      matchJson: '{}',
      onSourceChange: 1,
      relationKind: 'Rollup',
      sourceTableCode: 'T1',
      sourceTableDefId: 1,
      targetTableCode: 'T2',
      targetTableDefId: 2,
    },
  ],
};

/**
 * Версії методології (`/methodologies/<id>/versions`): чернетка-скрипт і опублікована формульна версія.
 *
 * ✎ 24.11: сторінка методології показує лише скрипти, формульні — у згорнутій історії; формульна версія тут, щоб
 * гейт сканував і таблицю історії (розгорнуту тест `MethodologyUi.a11y` сканує окремо).
 */
export const MethodologyVersionsFixture = [
  {
    calendarMode: 'Actual',
    createdByUserId: 1,
    effectiveFrom: null,
    engine: 'Script',
    id: 1,
    isEditable: true,
    level: 'Configuration',
    numericMode: 'Strict',
    status: 'Draft',
    traceLevel: 'ErrorsOnly',
    versionNumber: '2026.1',
  },
  {
    calendarMode: 'Actual',
    createdByUserId: 1,
    effectiveFrom: '2024-01-01',
    engine: 'Formulas',
    id: 2,
    isEditable: false,
    level: 'Configuration',
    numericMode: 'Strict',
    status: 'Published',
    traceLevel: 'ErrorsOnly',
    versionNumber: 'V1',
  },
];

/**
 * Порожня відповідь ПОТРІБНОЇ форми для кожного маршруту (незмінно з
 * попереднього єдиного файлу).
 */
/**
 * Покриття «виходи → колонки» версії методології (`BE-25`).
 *
 * ⛔ ОБ'ЄКТ, а не `[]` за замовчуванням — вкладка «Входи й виходи» редактора скрипта читає `outputs`/`waitingBindings`,
 * і на масиві маршрут упав би в екран помилки замість того, щоб намалювати
 * панель (та сама пастка, що з `/tables/status`).
 *
 * ⚠ Один вихід БЕЗ прив'язки (ґап-бейдж) і одна прив'язка, що чекає на вихід,
 * якого версія не оголошує (`waitingBindings`), — навмисно НЕПОРОЖНІ: інакше
 * гейт сканував би екран, де ані бейдж «нікуди не пише», ані блок «Waiting
 * bindings» жодного разу не з'явилися б, і контраст обох лишився б поза
 * перевіркою.
 */
export const MethodologyCoverageFixture = {
  methodologyVersionId: 1,
  outputs: [{ code: 'CO2', bindings: [] }],
  waitingBindings: [
    {
      id: 9,
      methodologyId: 1,
      tableDefId: 3,
      columnDefId: 55,
      outputCode: 'RETIRED',
      matchJson: '{}',
      isActive: true,
    },
  ],
};

/** Bindings of a methodology in short: a problem, an exception and an earlier version, so that both badges are scanned. */
const BindingSummaryFixture = {
  scriptVersion: 'V1',
  total: 9,
  templateVersions: [
    {
      templateVersionId: 4,
      templateCode: 'PLANT',
      templateNameL10n: { values: { en: 'Plant' } },
      version: '1.4',
      status: 'Published',
      isCurrent: true,
      automatic: { tables: 2, outputs: 2, pairs: 4, columns: 4 },
      issues: [
        { state: 'OutputWithoutColumn', tableCodes: ['T1'], outputCodes: ['CO2'], counts: { tables: 1, outputs: 1, pairs: 1, columns: 0 }, months: [] },
        { state: 'Condition', tableCodes: ['T2'], outputCodes: ['NOX'], counts: { tables: 1, outputs: 1, pairs: 1, columns: 1 }, months: [] },
      ],
    },
    {
      templateVersionId: 3,
      templateCode: 'PLANT',
      templateNameL10n: { values: { en: 'Plant' } },
      version: '1.3',
      status: 'Deprecated',
      isCurrent: false,
      automatic: { tables: 2, outputs: 2, pairs: 4, columns: 4 },
      issues: [],
    },
  ],
};

const ReadAt = '2026-09-20T03:00:12Z';
const sourceEntity = (id: number, code: string, over: Record<string, unknown>): Record<string, unknown> => ({
  code,
  dataSourceCode: 'PI-MAIN',
  dataSourceId: 1,
  displayName: null,
  entityPath: null,
  gapOverDays: null,
  id,
  isActive: true,
  keyAttribute: null,
  kind: 'TemplateView',
  lastRun: { errorMessage: null, finishedAt: ReadAt, pointsRetrieved: 2880, startedAt: '2026-09-20T03:00:00Z', status: 'Succeeded' },
  oldestGap: null,
  onMissingInSource: 'MarkOrphaned',
  registryDefId: null,
  target: null,
  transport: 'PiWebApi',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
  ...over,
});

/** What is read from the connections of the fixture: every state of a row. */
export const SourceEntitiesFixture = [
  sourceEntity(12, 'FLOW-01', {
    lastRun: { errorMessage: 'The source did not answer.', finishedAt: ReadAt, pointsRetrieved: 0, startedAt: ReadAt, status: 'Failed' },
    oldestGap: '2026-09-18T03:00:00Z',
    target: { kind: 'Calculation', id: 4, code: 'STACK_CALC', nameL10n: null, methodologyId: 9, methodologyCode: 'STACK-1' },
  }),
  sourceEntity(13, 'FLOW-02', {
    gapOverDays: 45,
    lastRun: { errorMessage: null, finishedAt: ReadAt, pointsRetrieved: 0, startedAt: ReadAt, status: 'Succeeded' },
    oldestGap: '2026-08-06T03:00:00Z',
  }),
  sourceEntity(14, 'STACKS', {
    kind: 'ElementTemplate',
    lastRun: null,
    registryDefId: 1,
    target: { kind: 'Registry', id: 1, code: 'STACKS', nameL10n: { values: { en: 'Stack list' } }, methodologyId: null, methodologyCode: null },
  }),
  sourceEntity(15, 'FLOW-03', {
    lastRun: { errorMessage: null, finishedAt: ReadAt, pointsRetrieved: 12, startedAt: ReadAt, status: 'Degraded' },
  }),
  sourceEntity(16, 'OLD-TABLE', { dataSourceCode: 'LAB-OLD', dataSourceId: 2, isActive: false, lastRun: null, transport: 'Rest' }),
];

export function emptyBodyFor(url: string): unknown {
  if (url.includes('/campaign/documents')) return CampaignDocumentsFixture;

  // ⚠ Сирий перелік мови (`GET /ui-strings?lang=`, `UiStringListResponse`) — НЕ каталог вище:
  // панель шаблонів повідомлень (`CL-6`) читає саме його, і без цієї форми гейт сканував би
  // падіння рендера, а не форму шаблону. Рядки — ті самі тексти сіду, еталон = значення.
  if (/\/ui-strings\?/.test(url)) {
    return {
      languageCode: 'en',
      items: Object.entries(Catalog)
        .filter(([key]) => key.startsWith('notifications.period'))
        .map(([key, value]) => ({ key, reference: value, value })),
    };
  }
  if (url.includes('/ui-strings/')) {
    return { languageCode: 'en', revision: 1, strings: Catalog };
  }
  if (url.includes('/health/')) return { status: 'Healthy', totalDurationMs: 1, checks: [] };

  if (url.includes('/security/my-groups') || url.endsWith('/groups')) {
    return {
      userId: 0,
      userName: 'test',
      provider: 'Windows',
      principalSid: null,
      groupsFromTicket: true,
      groups: [],
      unmatchedSids: [],
      personalRoleCodes: [],
      effectiveRoleCodes: [],
      expiredRoleCodes: [],
      groupAssignmentsInSystem: [],
    };
  }
  if (url.includes('/periods')) return { projectId: 0, periods: [] };

  if (url.includes('/mapping/preview')) {
    return {
      sourceEntityId: 0,
      code: 'test',
      displayName: null,
      fromUtc: '2026-09-01T00:00:00Z',
      toUtc: '2026-09-08T00:00:00Z',
      pointsSeen: 0,
      isTruncated: false,
      fields: [],
      rows: [],
      unmappedSourceFields: [],
      uncoveredColumns: [],
    };
  }
  /*
   * ⛔ Структура КОНКРЕТНОЇ версії (`/template-versions/<число>/structure`) —
   * НЕ порожня: версія без аркушів показує `EmptyState`, і гейт сканував би
   * сторінку версії без переліку аркушів, заради якого вона існує. До
   * `RouteShell` сюди приходило `NaN` (параметра не було), тож порожня
   * відповідь нічого не ховала — тепер ховала б.
   */
  if (/\/template-versions\/\d+\/structure$/.test(url)) return TemplateStructureFixture;

  if (url.includes('/structure')) {
    return { templateVersionId: 0, presentationRevision: 0, sheets: [], isEditable: true };
  }

  // ⛔ Зв'язки КОНКРЕТНОЇ версії — один зв'язок, а не порожній перелік: інакше
  // `TableRelationsPage` показує `EmptyState`, і таблиця зв'язків не
  // рендериться взагалі.
  if (/\/template-versions\/\d+\/relations$/.test(url)) return TableRelationsFixture;

  if (url.includes('/relations')) return { isEditable: true, relations: [] };

  // ⛔ ПЕРЕД `/definition`: чернетка опису живе під тим самим префіксом
  // (`BE-24` крок 2), і зворотний порядок віддав би їй опублікований опис —
  // тобто відповідь іншої форми, у якій немає ані `draft`, ані
  // `definitionVersion` поруч із ним.
  if (url.includes('/definition/draft')) return RegistryDefinitionDraftFixture;

  if (url.includes('/definition')) {
    // ⚠ Код береться з адреси: сторінка шле `/registries/<code>/definition`, і
    // відповідь про ІНШИЙ довідник була б неправдоподібною.
    const code = /\/registries\/([^/?]+)\/definition/.exec(url)?.[1];

    return {
      id: 0,
      code: code === undefined || code === '' ? 'test' : decodeURIComponent(code),
      nameL10n: { values: code === undefined || code === '' ? {} : { en: RegistryDefinitionName } },
      isTemporal: false,
      sourceKind: 'Local',
      definitionVersion: 1,
      dataRevision: 0,
      fields: [],
      relations: [],
      rules: [],
      mappings: [],
    };
  }

  // ⛔ Точний збіг, а не `includes('/me')`: під підрядок підпадав і
  // `/methodologies`, тож сторінка методик отримувала профіль замість переліку
  // і падала на `.map`. Поки сторож сканував DOM до відповідей, цього не було
  // видно (`settleQueries`).
  if (/\/api\/v1\/me(\?|$)/.test(url)) {
    return {
      userId: 0,
      userName: 'test',
      language: 'en',
      permissions: FullAccessPermissions,
      isSimulation: false,
    };
  }

  // Налаштування користувача (`BE-20`): порожньо — оболонка лишається на
  // локальних значеннях, і гейт сканує той самий вигляд, що й раніше.
  if (url.includes('/api/v1/me/preferences')) return [];

  // Черга «До погодження» (`ApprovalQueueSection`): сторінка з курсором, а не `[]`
  // за замовчуванням — інакше `approvalQueueItems` дає `[undefined]`, і `ApprovalRow`
  // падає, щойно в немоканому тесті відкривається шухляда.
  if (url.includes('/api/v1/me/approval-queue')) return { items: [], nextCursor: null };

  if (url.includes('/audit/cells')) return { items: [], nextCursor: null };

  // ⚠ Форми відповідей, а не `[]` за замовчуванням: матриця правил — об'єкт,
  // журнал доставок — сторінка з курсором (`NotificationRuleMatrix`,
  // `PagedResultOfNotificationDeliveryView`).
  if (url.includes('/notifications/rules')) return { eventKinds: [], rules: [] };
  // ⚠ Два поштові канали з РІЗНОЮ ознакою транспорту й один Teams: гейт має
  // сканувати і рядок «з налаштувань застосунку», і попередження «не
  // налаштовано» (`TransportSource`, контраст `statusWarning`), а не порожню
  // таблицю. Форма — як у видачі сервера
  // (`NotificationChannelView`, `c3652cee`): без host/port/useTls/from.
  if (/\/notifications\/channels(\?|$)/.test(url)) {
    return [
      {
        id: 1,
        kind: 'Smtp',
        name: 'Ops mailbox',
        isEnabled: true,
        hasSecret: false,
        modifiedAt: '2026-09-01T10:00:00Z',
        settings: { recipients: ['ops@example.org'], title: 'ECR' },
        transportFromConfiguration: true,
      },
      {
        id: 2,
        kind: 'Smtp',
        name: 'Legacy mailbox',
        isEnabled: true,
        hasSecret: false,
        modifiedAt: '2026-09-01T10:00:00Z',
        settings: { recipients: ['legacy@example.org'] },
        transportFromConfiguration: false,
      },
      {
        id: 3,
        kind: 'TeamsWebhook',
        name: 'Duty channel',
        isEnabled: true,
        hasSecret: false,
        modifiedAt: '2026-09-02T10:00:00Z',
        settings: { title: 'ECR' },
        transportFromConfiguration: false,
      },
    ];
  }
  if (url.includes('/notifications/deliveries')) return { items: [], nextCursor: null, totalCount: null };

  // ⛔ НЕ порожня сторінка — та сама причина, що у `DocumentSliceFixture`:
  // порожній журнал показує `EmptyState`, і таблиця знахідок не рендериться
  // взагалі. Тобто гейт доступності сканував би екран без того, заради чого
  // екран існує. Два рядки навмисно РІЗНІ: нерозв'язана помилка і закрите
  // попередження — два різні бейджі, два різні кольори.
  if (url.includes('/consistency/issues')) {
    return {
      items: [
        {
          id: 2,
          detectedAt: '2026-09-18T03:00:00Z',
          severity: 3,
          ruleCode: 'BROKEN_FK',
          entityType: 'doc.TableRow',
          entityId: 4021,
          message: 'Рядок 4021 посилається на екземпляр таблиці 77 періоду 202601, якого не існує.',
          resolvedAt: null,
          resolvedByUserId: null,
        },
        {
          id: 1,
          detectedAt: '2026-09-17T03:00:00Z',
          severity: 2,
          ruleCode: 'ORPHANED_CELL',
          entityType: 'doc.CellValue',
          entityId: 1188,
          message: 'Комірка рядка 1188 періоду 202601 посилається на запис довідника 9001, якого не існує.',
          resolvedAt: '2026-09-17T09:15:00Z',
          resolvedByUserId: 3,
        },
      ],
      nextCursor: null,
      totalCount: null,
    };
  }

  // CALC-RESULTS: огляд року — зведення й сторінки таблиць справжньої форми (місяці, групи, обидва види виходів).
  if (url.includes('/calculation-results/year')) return yearFixtureFor(url);
  if (url.includes('/calculation-results')) return [];

  // ⛔ НЕ порожній зріз — див. `DocumentSliceFixture`: порожній означав, що
  // сітка ніколи не рендерила жодної комірки, і гейт доступності перевіряв
  // сторінку документа без документа.
  // ⛔ ПЕРЕД зрізом, а не після: `/tables/status?` підпадає під регулярку
  // зрізу нижче, і без цього рядка панель заповненості отримувала б ОБ'ЄКТ
  // зрізу замість масиву. Знайдено не читанням — `renderFeedback` дав «сіток
  // у DOM нуль замість двох»: `summarize()` кликав `.some()` на об'єкті,
  // кидав, і маршрут цілком замінювався екраном помилки.
  if (url.includes('/tables/status')) return DocumentTableStatusFixture;

  if (/\/tables\/[^/?]+/.test(url)) return DocumentSliceFixture;

  if (url.includes('/tables')) return [DocumentTableFixture];

  if (url.includes('/validation')) return { documentId: 1, messages: [], periodKey: 0 };

  if (/\/documents\/[^/?]+\?/.test(url)) {
    return {
      businessKey: 'DOC-0001',
      createdAt: '2026-01-01T00:00:00Z',
      id: 1,
      projectId: 1,
      sheetCount: 1,
      sheetStates: { GEN: 'Draft' },
    };
  }

  /*
   * ⛔ Картка ОДНОГО шаблону (`UI-09`) — ПЕРЕД переліком нижче: `/templates`
   * входить у `paged`, тож без цього рядка картка отримала б `{items: []}`
   * замість `TemplateCard`, і сторінка показала б не картку, а падіння на
   * `dependents` — тобто гейт сканував би екран помилки.
   *
   * ⛔ Числа залежних НЕнульові й РІЗНІ (2 і 5): нуль сховав би сам рядок
   * (`KeyValue`, `D15-06`), а однакові дозволили б сумі збігтися зі
   * складовою. `isActive: true` — щоб у шапці був саме той стан, у якому
   * малюється кнопка архівування з підтвердженням.
   */
  // ⚠ Перелік версій шаблону — одна ЧЕРНЕТКА: саме з нього
  // `TemplateVersionPage` знає стан версії (`canPublish`). Без параметра в
  // адресі цей запит був вимкнений (`enabled: Number.isFinite(...)`).
  if (/\/templates\/\d+\/versions(\?|$)/.test(url)) return TemplateVersionListFixture;

  // ⚠ Версії методології — чернетка-скрипт і формульна історія: без них `MethodologyVersionsPage` показує лише
  // «немає версії-скрипта».
  if (/\/methodologies\/\d+\/versions$/.test(url)) return MethodologyVersionsFixture;
  if (/\/methodologies\/\d+\/bindings\/summary$/.test(url)) return BindingSummaryFixture;
  if (/\/methodologies\/\d+\/publications$/.test(url)) return { items: [], part: null };


  if (/\/versions\/\d+\/coverage$/.test(url)) return MethodologyCoverageFixture;

  if (/\/templates\/\d+$/.test(url)) {
    return {
      code: 'TPL-A11Y',
      createdAt: '2026-01-01T00:00:00Z',
      dependents: { documents: 5, projects: 2, publishedVersions: 1, versions: 3 },
      id: 1,
      isActive: true,
      nameL10n: { values: { en: 'Stationary sources' } },
    };
  }

  /*
   * ⛔ З'єднання (`UI-09`) — НЕ порожній перелік: порожній показав би
   * `EmptyState`, і гейт сканував би `/admin/sources` без таблиці з'єднань,
   * заради якої секція існує. Одне активне й одне вимкнене — два різні бейджі
   * й `aria-label` рядка лише на другому.
   */
  /*
   * ⛔ Каталог імен джерела (`ФВ-13.13`) — ПЕРЕД переліком з'єднань нижче:
   * `/data-sources` входить у його адресу як префікс, тож без цього рядка
   * вибір імені отримав би МАСИВ з'єднань замість сторінки `{items,
   * nextCursor}` — і `page.data.items` там немає взагалі.
   *
   * ⚠ Не порожньо: елемент і його атрибут з одиницею — те саме правило, що
   * для `DocumentSliceFixture`. Саме вікно закрите за замовчуванням (`L2`),
   * тож у чинному наборі цей запит не йде; рядок існує, щоб перший тест, який
   * його відкриє, не почав із розслідування, чому сітка порожня.
   */
  if (/\/data-sources\/\d+\/catalog(\?|$)/.test(url)) {
    return {
      items: [
        {
          code: 'Unit1',
          displayName: 'Unit 1',
          path: 'Plant/Unit1',
          kind: 'Element',
          dataType: 'Element',
          unitSymbol: null,
        },
        {
          code: 'CO2',
          displayName: 'CO2 flow',
          path: 'Plant/Unit1|CO2',
          kind: 'Attribute',
          dataType: 'Float64',
          unitSymbol: 't/h',
        },
      ],
      nextCursor: null,
    };
  }

  if (url.includes('/data-sources')) {
    return [
      {
        catalog: 'ProdAF',
        code: 'PI-MAIN',
        collectionSchedules: 3,
        endpoint: 'https://pi.example.invalid/piwebapi',
        hasSecret: false,
        id: 1,
        isActive: true,
        maxParallel: 4,
        nameL10n: { en: 'Main PI server' },
        rowVersion: 'AAAAAAAAB9E=',
        secondaryEndpoint: null,
        sourceEntities: 12,
        transport: 'PiWebApi',
      },
      {
        catalog: null,
        code: 'LAB-OLD',
        collectionSchedules: 0,
        endpoint: 'https://lab.example.invalid/api',
        hasSecret: false,
        id: 2,
        isActive: false,
        maxParallel: 1,
        nameL10n: { en: 'Old lab feed' },
        rowVersion: 'AAAAAAAAC7g=',
        secondaryEndpoint: null,
        sourceEntities: 2,
        transport: 'Rest',
      },
    ];
  }

  /*
   * ⛔ F294: що читається — НЕ порожньо: сканується таблиця з усіма станами рядка (збій, прогалина датою й «over 45 days»,
   * 0 точок, ще не читано, вимкнено) і з трьома видами призначення.
   */
  if (/\/api\/v1\/sources(\?|$)/.test(url)) return SourceEntitiesFixture;

  /*
   * ⚠ Журнал прогонів (ФВ-5.23) — НЕ порожній: порожній перелік показав би
   * `EmptyState`, і гейт сканував би секцію на `/admin/sources` без таблиці,
   * бейджа стану й фільтрів, заради яких вона й існує. Запит завжди йде з
   * рядком `?` (`listCollectionRuns`), тож перевірка вужча за голе
   * `includes('/collection-runs')` — інакше зачепила б і
   * `/collection-runs/{id}`, якого тут немає (шухляда відкривається лише
   * кліком, а не статичним скануванням сторінки).
   */
  if (url.includes('/api/v1/collection-runs?')) {
    return {
      items: [
        {
          id: 501,
          sourceEntityId: 12,
          sourceEntityCode: 'FLOW-01',
          sourceEntityName: 'Flow meter #1',
          dataSourceId: 1,
          dataSourceCode: 'PI-MAIN',
          rangeFrom: '2026-09-19T00:00:00Z',
          rangeTo: '2026-09-20T00:00:00Z',
          startedAt: '2026-09-20T03:00:00Z',
          finishedAt: '2026-09-20T03:00:12Z',
          durationMs: 12345,
          status: 'Succeeded',
          pointsRetrieved: 2880,
          isCatchUp: false,
          hasError: false,
          triggeredByUserId: null,
        },
      ],
      nextCursor: null,
      totalCount: null,
    };
  }


  /*
   * ⚠ Перелік документів — НЕ порожній і з `hasLateEdits` (`BE-09b`): інакше
   * гейт сканував би порожній стан, а позначка пізніх правок і сама таблиця
   * не потрапляли б під перевірку контрасту взагалі.
   */
  if (url.includes('/api/v1/documents?')) {
    return {
      items: [
        {
          businessKey: 'DOC-0001',
          createdAt: '2026-01-01T00:00:00Z',
          hasLateEdits: true,
          id: 1,
          projectId: 1,
          sheetCount: 1,
          sheetStates: { GEN: 'Draft' },
        },
      ],
      nextCursor: null,
    };
  }

  /*
   * ⛔ Реєстр мов — НЕ порожній, і це не «щоб було». Порожній перелік означав,
   * що на `/admin/ui-strings` не малювався ані вибір мови, ані панель обміну
   * CSV (`BE-13` ч.2): обидві не мають чого показати без мови-цілі
   * (`D15-06`). Тобто гейт доступності сканував би екран перекладу без
   * ЄДИНОГО елемента, який задає мову перекладу.
   *
   * ⚠ Склад — як у сіді (`09-seed.sql`, `MERGE sys_ecr.Language`): еталон
   * `en` і дві мови перекладу. Саме `isDefault` відрізняє їх, і рівно на цю
   * ознаку спирається `translationLanguages` — перелік з однією мовою не
   * показав би різниці між «усі мови» і «мови, крім еталона».
   */
  if (/\/api\/v1\/languages(\?|$)/.test(url)) {
    return [
      { code: 'en', nameNative: 'English', isDefault: true },
      { code: 'ru', nameNative: 'Русский', isDefault: false },
      { code: 'kz', nameNative: 'Қазақша', isDefault: false },
    ];
  }

  const paged = ['/documents', '/templates', '/users', '/projects'];

  return paged.some((entry) => url.includes(entry)) ? { items: [], nextCursor: null } : [];
}

/**
 * Реєструє заглушку `fetch` на весь файл (`beforeEach`/`afterEach`
 * кореневого рівня) — та сама поведінка, що й у попередньому єдиному файлі,
 * лише винесена сюди, щоб чотири розбиті файли викликали ОДИН і той самий
 * код, а не чотири копії, що можуть розійтися.
 */
/**
 * Ширина/висота для jsdom, щоб віртуалізована сітка взагалі намалювала рядки.
 *
 * ⛔ Без цього непорожній зріз (`DocumentSliceFixture`) не дає нічого:
 * RevoGrid віртуалізує рядки за РОЗМІРОМ вікна перегляду, а jsdom не рахує
 * розкладки і повертає нулі. Виміряно тут-таки: з порожніми розмірами
 * `revogr-data` лишається порожнім вузлом, і axe бачить сітку без жодної
 * комірки — рівно та сліпа пляма, через яку дефект контрасту й проїхав.
 *
 * ⚠ Висота з `ResizeObserver` (2400) НЕ дорівнює `clientHeight` (600)
 * навмисно: `revogr-viewport-scroll.componentDidLoad` віднімає від розміру
 * `contentRect` висоту шапки й підвалу, читаючи їх `clientHeight`. Рівні
 * значення дали б від'ємний розмір вікна перегляду — і знову жодного рядка,
 * але вже з виглядом «стаб є, отже все гаразд».
 */
const ViewportWidth = 900;
const ViewportHeight = 600;
const ObservedHeight = 2400;

/** Ставить розміри елементів і «живий» `ResizeObserver` на час файлу тестів. */
export function registerGridLayout(): void {
  const saved = new Map<string, PropertyDescriptor | undefined>();
  const savedRect = HTMLElement.prototype.getBoundingClientRect;
  const savedObserver = globalThis.ResizeObserver;

  beforeEach(() => {
    for (const [prop, value] of [
      ['clientWidth', ViewportWidth],
      ['clientHeight', ViewportHeight],
      ['offsetWidth', ViewportWidth],
      ['offsetHeight', ViewportHeight],
    ] as const) {
      saved.set(prop, Object.getOwnPropertyDescriptor(HTMLElement.prototype, prop));
      Object.defineProperty(HTMLElement.prototype, prop, { configurable: true, value });
    }

    HTMLElement.prototype.getBoundingClientRect = function rect(): DOMRect {
      return {
        x: 0,
        y: 0,
        width: ViewportWidth,
        height: ViewportHeight,
        top: 0,
        left: 0,
        right: ViewportWidth,
        bottom: ViewportHeight,
        toJSON: () => ({}),
      } as DOMRect;
    };

    // ⚠ Заглушка з `test/setup.ts` НІКОЛИ не викликає колбек — саме тому
    // сітка й не дізнавалася свого розміру. Тут колбек викликається один раз
    // одразу після `observe`, як це робить справжній браузер.
    globalThis.ResizeObserver = class {
      private readonly callback: ResizeObserverCallback;

      constructor(callback: ResizeObserverCallback) {
        this.callback = callback;
      }

      observe(target: Element): void {
        setTimeout(() => {
          this.callback(
            [
              {
                target,
                contentRect: { width: ViewportWidth, height: ObservedHeight },
              } as unknown as ResizeObserverEntry,
            ],
            this as unknown as ResizeObserver,
          );
        }, 0);
      }

      unobserve(): void {}
      disconnect(): void {}
    } as unknown as typeof ResizeObserver;
  });

  afterEach(() => {
    for (const [prop, descriptor] of saved) {
      if (descriptor === undefined) delete (HTMLElement.prototype as unknown as Record<string, unknown>)[prop];
      else Object.defineProperty(HTMLElement.prototype, prop, descriptor);
    }
    saved.clear();

    HTMLElement.prototype.getBoundingClientRect = savedRect;
    globalThis.ResizeObserver = savedObserver;
  });
}

export function registerA11yFetchMock(): void {
  // ⛔ Розміри ставляться разом із заглушкою мережі, а не окремим викликом у
  // кожному з чотирьох файлів: непорожній зріз без розмірів не малює жодної
  // комірки, тобто половина без половини не працює зовсім.
  registerGridLayout();

  beforeEach(() => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) =>
        Promise.resolve(
          new Response(JSON.stringify(emptyBodyFor(String(input))), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        ),
      ),
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });
}
