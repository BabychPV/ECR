import { Suspense, createElement, lazy, type JSX } from 'react';
import { Loader, Center } from '@mantine/core';
import { createBrowserRouter, Navigate, type RouteObject } from 'react-router-dom';
import { AdminLayout } from './AdminLayout';
import { LegacyProjectRedirect, LegacyProjectTabRedirect, ProjectTab } from './projectRoutes';
import { AppLayout } from './AppLayout';
import { HomeRoute } from './HomeRoute';
import { RootErrorPage } from './RootErrorPage';
import { RouteErrorPage } from './RouteErrorPage';
import { RouteGuard } from './RouteGuard';
import {
  AuditPage,
  CampaignOverviewPage,
  ChangePasswordPage,
  ConsistencyIssuesPage,
  DependencyGraphPage,
  DocumentPage,
  DocumentsPage,
  ExternalCalculationsPage,
  FlaringPage,
  GasCompositionPage,
  HealthPage,
  JobsPage,
  MappingPreviewPage,
  PiDataPage,
  PipelinePage,
  MethodologiesPage,
  MethodologyScriptPage,
  MethodologyVersionsPage,
  MyGroupsPage,
  HelpPage,
  NotificationsPage,
  PermitsPage,
  ProjectLayout,
  ProjectsPage,
  RegistriesPage,
  RegistryConstructorPage,
  ReportDatasetEditorPage,
  ReportDatasetsPage,
  SecurityPage,
  SourcesPage,
  TableRelationsPage,
  TemplateVersionPage,
  TemplatesPage,
  UiStringsPage,
  UnitsPage,
} from './routePrefetch';
import { TemplateVersionLayout } from './TemplateVersionLayout';
import { childPath, relativePath, routes, type RouteHandle } from './routes';

/**
 * Маршрути застосунку.
 *
 * ⚠ Сторінки завантажуються **ліниво**. Конструктор шаблонів і конфігуратор
 * методологій разом важать більше, ніж уся решта: класти їх у початковий
 * бандл означало б, що оператор, який лише заповнює таблицю, щоранку
 * завантажує редактори, яких не відкриє.
 *
 * ⚠ Самі лінивi компоненти (`lazy(...)`) тепер визначені в `./routePrefetch`
 * (`PR nav-arch #5`), не тут: той самий завантажувач, яким тут монтується
 * `<TemplatesPage/>` і т. д., там-таки прогріває чанк на hover/focus навбару
 * (`useRoutePrefetch.ts`) — одна фабрика `import()` на сторінку, а не дві
 * незалежні (по одній на "монтування" і на "прогрів"), які могли б розійтися.
 *
 * ⛔ Маршрутів `/reports/*` НЕМАЄ: звітність лишається в SSRS (D-52) над сирим шаром `rpt.*`.
 * ✎ P-1124-3 (D-609, людина 24.11): `/admin/snapshots` (зрізи звітів) прибрано повністю.
 */
const LoginPage = lazy(async () => ({ default: (await import('@/pages/LoginPage')).LoginPage }));
// ✎ b4b: 403/404 за макетом стали більшими (піктограма, «Did you mean», копіювання) —
// лінивими, щоб не додавати їх у спільний чанк оболонки кожного маршруту.
const ForbiddenPage = lazy(async () => ({ default: (await import('./ForbiddenPage')).ForbiddenPage }));
const NotFoundPage = lazy(async () => ({ default: (await import('./NotFoundPage')).NotFoundPage }));

/**
 * Дані довідника (`ФВ-8.12`) — лінивий чанк; заходять із переліку довідників, тому, як і картка
 * шаблону нижче, поза реєстром прогріву навбару.
 */
const RegistryDataPage = lazy(async () => ({
  default: (await import('@/features/registries/rc812/RegistryDataPage')).RegistryDataPage,
}));

/**
 * Картка шаблону (`UI-09`) — лінива, як і решта сторінок.
 *
 * ⚠ Оголошена ТУТ, а не в `routePrefetch.ts`, свідомо: той реєстр існує для
 * прогріву за наміром із НАВБАРУ (`useRoutePrefetch`), а на цю сторінку
 * заходять із рядка переліку шаблонів. Запис у реєстрі прогріву, якого ніхто
 * не кличе, — це третій спосіб адресувати той самий маршрут без жодного
 * споживача.
 */
const TemplateCardPage = lazy(async () => ({
  default: (await import('@/pages/admin/TemplateCardPage')).TemplateCardPage,
}));

/**
 * «Calculation results» за рік (CALC-RESULTS.md) — лінивий чанк: сюди заходять із документа («All months»), не з
 * навбару, тож реєстру прогріву він не потрібен (як картка шаблону вище).
 */
const CalculationResultsPage = lazy(async () => ({
  default: (await import('@/pages/CalculationResultsPage')).CalculationResultsPage,
}));

/**
 * Редактор master-detail довідника (`ФВ-8.16`) — лінивий чанк, як і картка шаблону вище: сюди
 * заходять із конструктора довідника, а не з навбару, тож реєстру прогріву він не потрібен.
 */
const CompositionEditorPage = lazy(async () => ({
  default: (await import('@/features/registries/rc816/CompositionEditorPage')).CompositionEditorPage,
}));

/**
 * Вплив правки довідника (RT-25) — лінивий чанк; заходять із переліку довідників, не з навбару.
 */
const RegistryImpactPage = lazy(async () => ({
  default: (await import('@/features/registries/impact/RegistryImpactPage')).RegistryImpactPage,
}));

/**
 * Підсторінки Permits (PM-06) — ліниві чанки, як і сторінки довідника вище: заходять зі смуги
 * посилань розділу, а не з навбару, тож реєстру прогріву вони не потрібні (у ньому лише `PermitsPage`).
 */
const PermitTypesPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitTypesPage')).PermitTypesPage,
}));
const PermitTypeEditorPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitTypeEditorPage')).PermitTypeEditorPage,
}));
const PermitListsPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitListsPage')).PermitListsPage,
}));
const PermitGroupsPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitGroupsPage')).PermitGroupsPage,
}));
const PermitBindingsPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitBindingsPage')).PermitBindingsPage,
}));
const PermitBindingPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitBindingPage')).PermitBindingPage,
}));
const PermitNaePage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitNaePage')).PermitNaePage,
}));
const PermitPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitPage')).PermitPage,
}));
const PermitAirImportPage = lazy(async () => ({
  default: (await import('@/pages/admin/PermitAirImportPage')).PermitAirImportPage,
}));

/**
 * Межа очікування для маршрутів поза каркасом.
 *
 * ⚠ Сторінка входу рендериться поза `AppLayout`, тобто поза його `<Suspense>`.
 * Власна межа тут не рятує від аварії — `RouterProvider` має свою, — вона
 * задає, ЩО видно, поки вантажиться чанк. Без неї це порожній білий екран, а
 * перше, що бачить кожен користувач системи, — саме ця сторінка.
 *
 * ⚠ Тут спінер, а не скелет: форма входу коротка й з'являється миттєво, а
 * скелет із трьох смуг на весь екран виглядав би як зламана сторінка.
 */
function Chunk({ children }: { children: JSX.Element }): JSX.Element {
  return (
    <Suspense
      fallback={
        <Center h="100vh">
          <Loader size="sm" />
        </Center>
      }
    >
      {children}
    </Suspense>
  );
}

/**
 * Обгортає елемент маршруту рольовим гардом (`PR nav-arch #4`, `Q-279`).
 *
 * ⚠ Викликається ДЛЯ КОЖНОГО дочірнього маршруту `AppLayout` нижче, не лише
 * для записів із `handle.permission` — `RouteGuard` сам пропускає рендер
 * наскрізь, коли права в записі немає (`RouteGuard.tsx`). Один виклик на
 * кожен `element:` — це навмисно ОДНА форма для всього дерева: розрізняти
 * «цей маршрут обгорнутий, а той ні» на око за 20 записами реєстру — це і є
 * той клас неоднорідності, якому реєстр (`Q-276`) заважає для шляхів і
 * лейблів, а `guarded()` — для гарда.
 */
function guarded(handle: RouteHandle, element: JSX.Element): JSX.Element {
  return <RouteGuard handle={handle}>{element}</RouteGuard>;
}

/**
 * Межа помилки рендера для ВСІХ дочірніх маршрутів `AppLayout` (`D14-11`).
 *
 * ⚠ Це ОДИН безшляховий маршрут-обгортка, а не `errorElement` на кожному з
 * 22 листків. Різниця не косметична: обгортка покриває дітей ЗА ПОБУДОВОЮ —
 * новий маршрут, доданий у масив нижче, захищений, навіть якщо автор про цю
 * межу не знав. Перелік із 22 повторень цієї властивості не має: один
 * пропущений рядок — і саме той маршрут падає так само, як падав увесь
 * застосунок до цієї зміни, і помітити це можна лише живим переходом.
 *
 * ⚠ Обгортка стоїть ПІД `AppLayout`, а не на ньому: React Router підставляє
 * `errorElement` замість вмісту ТОГО маршруту, що його оголосив. На корені
 * `/` це знесло б разом із помилкою й навігацію, і шапку — тобто дало б ту
 * саму втрату застосунку, від якої `D14-11` і рятує. Тут же
 * `RouteErrorPage` малюється в `<Outlet/>` каркаса: меню й шапка живі, падає
 * лише вміст.
 *
 * ⚠ У безшляхового маршруту немає власного `element` — React Router рендерить
 * `<Outlet/>` за замовчуванням, тож зайвого рівня в дереві не з'являється.
 */
export function withRenderErrorBoundary(children: RouteObject[]): RouteObject[] {
  return [{ errorElement: <RouteErrorPage />, children }];
}

/**
 * Каталог компонентів — лише в розробці (модуль 7.8).
 *
 * ⛔ У збірці для розгортання маршруту НЕМАЄ взагалі, і це не про безпеку, а
 * про розмір і чесність: сторінка тягне всі спільні компоненти одразу, тобто
 * зводить нанівець сенс лінивих маршрутів, а в переліку адрес системи
 * з'явилася б сторінка, якої в системі немає.
 *
 * ⚠ Поза AppLayout: інакше вона потребувала б входу і була б недоступна саме
 * тоді, коли потрібна, — при налаштуванні вигляду на чистій машині.
 */
const devRoutes = import.meta.env.DEV
  ? [
      {
        path: '/_kitchen-sink',
        element: (
          <Chunk>
            {createElement(
              lazy(async () => ({
                default: (await import('@/pages/KitchenSinkPage')).KitchenSinkPage,
              })),
            )}
          </Chunk>
        ),
      },
      {
        // ⚠ Стенд віртуалізації 500×60 (`ФВ-14.29`), міряє `e2e/virtualGrid.spec.ts`.
        path: '/_virtual-grid',
        element: (
          <Chunk>
            {createElement(
              lazy(async () => ({
                default: (await import('@/pages/VirtualGridStandPage')).VirtualGridStandPage,
              })),
            )}
          </Chunk>
        ),
      },
      {
        // ⚠ Стенд черги клавіш у справжньому RevoGrid (T3-01 → T4-01), міряє `e2e/keyCommitGateLive.spec.ts`.
        path: '/_key-commit-gate',
        element: (
          <Chunk>
            {createElement(
              lazy(async () => ({
                default: (await import('@/pages/KeyCommitGateStandPage')).KeyCommitGateStandPage,
              })),
            )}
          </Chunk>
        ),
      },
      {
        // ⚠ Те саме у справжньому `DocumentGrid` із сервером у браузері (T5-01).
        path: '/_key-commit-gate/document',
        element: (
          <Chunk>
            {createElement(
              lazy(async () => ({
                default: (await import('@/pages/DocumentGridGateStandPage')).DocumentGridGateStandPage,
              })),
            )}
          </Chunk>
        ),
      },
    ]
  : [];

/**
 * Межа помилки на КОЖНОМУ маршруті верхнього рівня (✎ 25.11) — останній рубіж під маршрутизатором.
 *
 * ⚠ Ловить те, що падає ВИЩЕ за `withRenderErrorBoundary`: сам каркас `AppLayout` (його лінивий шматок
 * `IdleSignOut` після оновлення — live 25.11), сторінку входу, службові стенди. Без неї React Router малює
 * власний розробницький екран («Unexpected Application Error! … Hey developer 👋»).
 *
 * ⚠ Функцією над усім масивом, а не рядком у кожному записі: новий маршрут верхнього рівня захищений за
 * побудовою. Наявний `errorElement` не перезаписується.
 */
export function withRootErrorElement(routes: RouteObject[]): RouteObject[] {
  return routes.map((route) => ('errorElement' in route && route.errorElement !== undefined
    ? route
    : { ...route, errorElement: <RootErrorPage /> }) as RouteObject);
}

export const router = createBrowserRouter(withRootErrorElement([
  ...devRoutes,
  { path: '/login', element: <Chunk><LoginPage /></Chunk> },
  {
    path: '/',
    element: <AppLayout />,
    children: withRenderErrorBoundary([
      // ⚠ Шлях і `handle` кожного маршруту нижче беруться з реєстру
      // (`./routes`) — єдиного місця, де ці рядки набираються руками.
      // `index: true` — виняток: домашній маршрут не має власного сегмента,
      // тож `routes.home.path` ('/') тут не застосовний як `path`.
      // ⛔ FP-1: роль без `Document.View`, але з `Report.ViewRegulatory`, стартує зі зрізів.
      {
        index: true,
        element: guarded(
          routes.home.handle,
          <HomeRoute>
            <DocumentsPage />
          </HomeRoute>,
        ),
        handle: routes.home.handle,
      },
      {
        // ✎ doc-flow-ui-polish AC-x: `/documents` без id — адресу набирають і діляться нею; без маршруту вона падала в «Page
        // not found» навіть для акаунта без прав. Тепер — на головну, а охоронець головної скаже «Немає доступу».
        path: 'documents',
        element: <Navigate to="/" replace />,
      },
      {
        path: childPath(routes.changePassword),
        element: guarded(routes.changePassword.handle, <ChangePasswordPage />),
        handle: routes.changePassword.handle,
      },
      {
        path: childPath(routes.myGroups),
        element: guarded(routes.myGroups.handle, <MyGroupsPage />),
        handle: routes.myGroups.handle,
      },
      {
        path: childPath(routes.help),
        element: guarded(routes.help.handle, <HelpPage />),
        handle: routes.help.handle,
      },
      {
        path: childPath(routes.documentDetail),
        element: guarded(routes.documentDetail.handle, <DocumentPage />),
        handle: routes.documentDetail.handle,
      },
      {
        path: childPath(routes.documentResults),
        element: guarded(routes.documentResults.handle, <CalculationResultsPage />),
        handle: routes.documentResults.handle,
      },

      // ✎ Projects (макет 08.11): перелік проєктів і проєкт із вкладками Periods · Templates · Lifecycle · General (✎ 24.11).
      {
        path: childPath(routes.projects),
        element: guarded(routes.projects.handle, <ProjectsPage />),
        handle: routes.projects.handle,
      },
      {
        path: childPath(routes.projectDetail),
        element: guarded(routes.projectDetail.handle, <ProjectLayout />),
        handle: routes.projectDetail.handle,
        children: [
          { index: true, element: <Navigate to="periods" replace /> },
          {
            path: relativePath(routes.projectPeriods, 'projects/:id'),
            element: <ProjectTab tab="periods" />,
            handle: routes.projectPeriods.handle,
          },
          {
            path: relativePath(routes.projectTemplates, 'projects/:id'),
            element: <ProjectTab tab="templates" />,
            handle: routes.projectTemplates.handle,
          },
          {
            path: relativePath(routes.projectLifecycle, 'projects/:id'),
            element: <ProjectTab tab="lifecycle" />,
            handle: routes.projectLifecycle.handle,
          },
          {
            path: relativePath(routes.projectGeneral, 'projects/:id'),
            element: <ProjectTab tab="general" />,
            handle: routes.projectGeneral.handle,
          },
          {
            path: relativePath(routes.projectStandIns, 'projects/:id'),
            element: <ProjectTab tab="stand-ins" />,
            handle: routes.projectStandIns.handle,
          },
          // ✎ 24.11: колишня вкладка Settings — закладки й посилання ведуть на Templates.
          { path: 'settings', element: <LegacyProjectTabRedirect tab="templates" /> },
        ],
      },

      /**
       * Секція `/admin/*` — проміжний layout-маршрут (`PR nav-arch #2`,
       * директива: «мінімум `/admin/*`»). Усе, що раніше було 17 прямими
       * дітьми `AppLayout` під префіксом `admin/`, тепер — діти ЦЬОГО
       * `<Route>`: `AdminLayout` монтує `<Outlet/>` між `AppLayout` і кожною
       * адмінською сторінкою.
       *
       * ⚠ Рольовий гард (`PR nav-arch #4`, `Q-279`) НЕ стоїть на самому
       * `AdminLayout` — 17 сторінок секції вимагають 17 РІЗНИХ прав
       * (`Template.Edit`, `Registry.View`, `Security.ManageRoles`…), тож
       * один гард на рівні секції або пропускав би зайве, або забороняв би
       * забагато. Гард (`guarded()`, `RouteGuard.tsx`) обгортає кожен ЛИСТ
       * окремо, читаючи його ВЛАСНИЙ `handle.permission` з реєстру —
       * `AdminLayout` лишається тим самим голим `Outlet`, яким і був.
       *
       * ⚠ `path: 'admin'` тут — ЄДИНЕ місце, де сегмент `admin` набирається
       * руками: усі шляхи нижче — `relativePath(routes.X, 'admin')`, тобто
       * похідні від АБСОЛЮТНИХ шляхів реєстру (`routes.ts`), а не другий
       * незалежний рядковий літерал.
       */
      {
        path: 'admin',
        element: <AdminLayout />,
        children: [
          {
            path: relativePath(routes.adminTemplates, 'admin'),
            element: guarded(routes.adminTemplates.handle, <TemplatesPage />),
            handle: routes.adminTemplates.handle,
          },

          /**
           * Секція `admin/templates/:id/*` — другий кандидат на власний
           * layout, названий директивою прямо («`templates/:id/*` як секція
           * з власними вкладками версій/зв'язків»): `TemplateVersionPage` і
           * `TableRelationsPage` належать одному шаблону/версії
           * (спільні `:id`/`:versionId`).
           *
           * ⚠ `path: 'templates/:id'` — синтетичний вузол вкладеності, не
           * запис реєстру: у `routes.ts` немає сторінки на самому
           * `/admin/templates/:id` (без `/versions/:versionId`) — цей
           * рівень існує лише для того, щоб два дочірні маршрути ділили
           * один `<Outlet/>` і один параметр `:id`.
           */
          {
            path: 'templates/:id',
            element: guarded(routes.adminTemplateSection.handle, <TemplateVersionLayout />),
            // ⚠ `handle` цього синтетичного вузла живе в `routes.ts`
            // (`routes.adminTemplateSection`), не тут — той самий інваріант,
            // що й для листових маршрутів нижче (`PR nav-arch #3`,
            // breadcrumbs читають назву шаблону саме з цього `handle`).
            handle: routes.adminTemplateSection.handle,
            children: [
              /**
               * Лист самої секції (`UI-09`): картка шаблону.
               *
               * ⛔ `index: true`, а не окремий запис реєстру: `routes.ts`
               * стереже УНІКАЛЬНІСТЬ шляхів (`routeConfig.test.ts`), а шлях
               * цього листа — рівно `adminTemplateSection.path`. Другий запис
               * із тією самою адресою завалив би сторожа, і це правильно: дві
               * назви однієї адреси — це початок розходження.
               *
               * ⛔ `handle` тут НЕ ставиться — і це не пропуск. `useMatches()`
               * віддав би індексний матч із тим самим `pathname`, що й
               * layout-вузол вище, тож `Breadcrumbs` (`key:
               * `match:${pathname}``) отримав би ДВІ однакові крихти поспіль і
               * два однакові ключі React. Назву шаблону в ланцюжок уже кладе
               * сам `adminTemplateSection`.
               *
               * ⚠ `lazy()` стоїть тут, а не в `routePrefetch.ts`, з тієї самої
               * причини, що й `LoginPage` вище: прогрів за наміром гріє пункти
               * НАВБАРУ, а на цю сторінку заходять із переліку шаблонів, тобто
               * з рядка таблиці — реєстру прогріву вона не потребує.
               */
              {
                index: true,
                element: guarded(routes.adminTemplateSection.handle, <TemplateCardPage />),
              },
              {
                path: relativePath(routes.adminTemplateVersion, 'admin/templates/:id'),
                element: guarded(routes.adminTemplateVersion.handle, <TemplateVersionPage />),
                handle: routes.adminTemplateVersion.handle,
              },
              {
                path: relativePath(routes.adminTemplateVersionRelations, 'admin/templates/:id'),
                element: guarded(routes.adminTemplateVersionRelations.handle, <TableRelationsPage />),
                handle: routes.adminTemplateVersionRelations.handle,
              },
            ],
          },

          {
            path: relativePath(routes.adminRegistries, 'admin'),
            element: guarded(routes.adminRegistries.handle, <RegistriesPage />),
            handle: routes.adminRegistries.handle,
          },
          {
            path: relativePath(routes.adminRegistryData, 'admin'),
            element: guarded(routes.adminRegistryData.handle, <RegistryDataPage />),
            handle: routes.adminRegistryData.handle,
          },
          {
            path: relativePath(routes.adminRegistryDefinition, 'admin'),
            element: guarded(routes.adminRegistryDefinition.handle, <RegistryConstructorPage />),
            handle: routes.adminRegistryDefinition.handle,
          },
          {
            path: relativePath(routes.adminRegistryComposition, 'admin'),
            element: guarded(routes.adminRegistryComposition.handle, <CompositionEditorPage />),
            handle: routes.adminRegistryComposition.handle,
          },
          {
            path: relativePath(routes.adminRegistryImpact, 'admin'),
            element: guarded(routes.adminRegistryImpact.handle, <RegistryImpactPage />),
            handle: routes.adminRegistryImpact.handle,
          },
          {
            path: relativePath(routes.adminPermits, 'admin'),
            element: guarded(routes.adminPermits.handle, <PermitsPage />),
            handle: routes.adminPermits.handle,
          },
          {
            path: relativePath(routes.adminPermitTypes, 'admin'),
            element: guarded(routes.adminPermitTypes.handle, <PermitTypesPage />),
            handle: routes.adminPermitTypes.handle,
          },
          {
            path: relativePath(routes.adminPermitTypeEditor, 'admin'),
            element: guarded(routes.adminPermitTypeEditor.handle, <PermitTypeEditorPage />),
            handle: routes.adminPermitTypeEditor.handle,
          },
          {
            path: relativePath(routes.adminPermitLists, 'admin'),
            element: guarded(routes.adminPermitLists.handle, <PermitListsPage />),
            handle: routes.adminPermitLists.handle,
          },
          {
            path: relativePath(routes.adminPermitGroups, 'admin'),
            element: guarded(routes.adminPermitGroups.handle, <PermitGroupsPage />),
            handle: routes.adminPermitGroups.handle,
          },
          {
            path: relativePath(routes.adminPermitBindings, 'admin'),
            element: guarded(routes.adminPermitBindings.handle, <PermitBindingsPage />),
            handle: routes.adminPermitBindings.handle,
          },
          {
            path: relativePath(routes.adminPermitBinding, 'admin'),
            element: guarded(routes.adminPermitBinding.handle, <PermitBindingPage />),
            handle: routes.adminPermitBinding.handle,
          },
          {
            path: relativePath(routes.adminPermitNae, 'admin'),
            element: guarded(routes.adminPermitNae.handle, <PermitNaePage />),
            handle: routes.adminPermitNae.handle,
          },
          {
            path: relativePath(routes.adminPermit, 'admin'),
            element: guarded(routes.adminPermit.handle, <PermitPage />),
            handle: routes.adminPermit.handle,
          },
          {
            path: relativePath(routes.adminPermitImport, 'admin'),
            element: guarded(routes.adminPermitImport.handle, <PermitAirImportPage />),
            handle: routes.adminPermitImport.handle,
          },
          {
            path: relativePath(routes.adminMethodologies, 'admin'),
            element: guarded(routes.adminMethodologies.handle, <MethodologiesPage />),
            handle: routes.adminMethodologies.handle,
          },
          {
            // ⚠ Голий `/admin/methodologies/:id` не має власного екрана (список веде одразу на
            // `…/versions`), але адресу набирають і діляться нею — замість «Page not found»
            // замінюємо запис історії на екран версій. Відносний `to` — від самого маршруту.
            path: 'methodologies/:id',
            element: <Navigate to="versions" replace />,
          },
          {
            path: relativePath(routes.adminMethodologyVersions, 'admin'),
            element: guarded(routes.adminMethodologyVersions.handle, <MethodologyVersionsPage />),
            handle: routes.adminMethodologyVersions.handle,
          },
          {
            path: relativePath(routes.adminMethodologyScript, 'admin'),
            element: guarded(routes.adminMethodologyScript.handle, <MethodologyScriptPage />),
            handle: routes.adminMethodologyScript.handle,
          },
          {
            path: relativePath(routes.adminSecurity, 'admin'),
            element: guarded(routes.adminSecurity.handle, <SecurityPage />),
            handle: routes.adminSecurity.handle,
          },
          /*
           * ✎ Projects (макет 08.11): колишні «Periods» і «Project settings» — перенаправлення на «Projects»
           * (`?projectId=` веде одразу у вкладку проєкту), без сторінки помилки. Не записи реєстру: пунктів меню й
           * крихт у них немає, як і в `/403`.
           */
          { path: 'periods', element: <LegacyProjectRedirect tab="periods" /> },
          { path: 'projects', element: <LegacyProjectRedirect tab="templates" /> },
          {
            path: relativePath(routes.adminSources, 'admin'),
            element: guarded(routes.adminSources.handle, <SourcesPage />),
            handle: routes.adminSources.handle,
          },
          {
            path: relativePath(routes.adminDependencyGraph, 'admin'),
            element: guarded(routes.adminDependencyGraph.handle, <DependencyGraphPage />),
            handle: routes.adminDependencyGraph.handle,
          },
          {
            path: relativePath(routes.adminMapping, 'admin'),
            element: guarded(routes.adminMapping.handle, <MappingPreviewPage />),
            handle: routes.adminMapping.handle,
          },
          {
            path: relativePath(routes.adminPiData, 'admin'),
            element: guarded(routes.adminPiData.handle, <PiDataPage />),
            handle: routes.adminPiData.handle,
          },
          {
            path: relativePath(routes.adminPipeline, 'admin'),
            element: guarded(routes.adminPipeline.handle, <PipelinePage />),
            handle: routes.adminPipeline.handle,
          },
          {
            path: relativePath(routes.adminJobs, 'admin'),
            element: guarded(routes.adminJobs.handle, <JobsPage />),
            handle: routes.adminJobs.handle,
          },
          {
            path: relativePath(routes.adminCampaign, 'admin'),
            element: guarded(routes.adminCampaign.handle, <CampaignOverviewPage />),
            handle: routes.adminCampaign.handle,
          },
          {
            path: relativePath(routes.adminAudit, 'admin'),
            element: guarded(routes.adminAudit.handle, <AuditPage />),
            handle: routes.adminAudit.handle,
          },
          {
            path: relativePath(routes.adminReportDatasets, 'admin'),
            element: guarded(routes.adminReportDatasets.handle, <ReportDatasetsPage />),
            handle: routes.adminReportDatasets.handle,
          },
          {
            path: relativePath(routes.adminReportDataset, 'admin'),
            element: guarded(routes.adminReportDataset.handle, <ReportDatasetEditorPage />),
            handle: routes.adminReportDataset.handle,
          },
          {
            path: relativePath(routes.adminUnits, 'admin'),
            element: guarded(routes.adminUnits.handle, <UnitsPage />),
            handle: routes.adminUnits.handle,
          },
          {
            path: relativePath(routes.adminGasComposition, 'admin'),
            element: guarded(routes.adminGasComposition.handle, <GasCompositionPage />),
            handle: routes.adminGasComposition.handle,
          },
          {
            path: relativePath(routes.adminExternalCalculations, 'admin'),
            element: guarded(routes.adminExternalCalculations.handle, <ExternalCalculationsPage />),
            handle: routes.adminExternalCalculations.handle,
          },
          // ✎ integ-calc-pi-4: старий адрес «Факели» живе як редирект (закладки, `?panel=`, `?q=`).
          { path: 'flaring', element: <FlaringPage /> },
          {
            path: relativePath(routes.adminConsistency, 'admin'),
            element: guarded(routes.adminConsistency.handle, <ConsistencyIssuesPage />),
            handle: routes.adminConsistency.handle,
          },
          {
            path: relativePath(routes.adminUiStrings, 'admin'),
            element: guarded(routes.adminUiStrings.handle, <UiStringsPage />),
            handle: routes.adminUiStrings.handle,
          },
          {
            path: relativePath(routes.adminNotifications, 'admin'),
            element: guarded(routes.adminNotifications.handle, <NotificationsPage />),
            handle: routes.adminNotifications.handle,
          },
          {
            path: relativePath(routes.adminHealth, 'admin'),
            element: guarded(routes.adminHealth.handle, <HealthPage />),
            handle: routes.adminHealth.handle,
          },
        ],
      },

      /**
       * `/403` (`UI-09`, L-правило про доступ) — маршрут-ціль
       * `<Navigate to="/403" .../>` із `RouteGuard.tsx`.
       *
       * ⚠ НЕ запис `routes.ts` — той самий інваріант, що й `path: '*'`
       * нижче: реєстр стереже показ у навбарі/breadcrumbs/гарди для сторінок
       * ЗАСТОСУНКУ, а `/403`, як і `/404`, — стан ПОМИЛКИ, не пункт меню
       * (`routes.test.ts` читає лише `path:` літерали `routes.ts`, тому цей
       * рядок і не мусить туди потрапляти — навмисно, не пропуск).
       *
       * ⛔ Без власного `guarded()`: сторінка відмови в доступі сама не
       * вимагає права — інакше відмова в доступі до маршруту, куди
       * перенаправляє відмова в доступі, дала б нескінченний цикл
       * редиректів.
       */
      // ✎ b4b: крихта «Access denied» (макет `screens-work.js`, `title` сторінки) —
      // лише `labelKey`, без права й без пункту меню.
      { path: '403', element: <ForbiddenPage />, handle: { labelKey: 'nav.accessDenied.crumb' } },

      // ⛔ ОБОВ'ЯЗКОВО останній: `react-router` сортує дітей за специфічністю
      // незалежно від порядку оголошення, тож місце в масиві тут не впливає
      // на пріоритет зіставлення — коментар лише про порядок читання файлу.
      // Ловить будь-яку адресу під `/`, якої немає в жодному записі вище
      // (застаріле посилання, помилка в URL): без цього дочірнього маршруту
      // React Router не знаходив ЖОДНОГО збігу і показував власний,
      // розробницький дефолтний екран («Unexpected Application Error!») —
      // знайдено живим переходом на неіснуючу адресу, не тестом.
      { path: '*', element: <NotFoundPage />, handle: { labelKey: 'nav.notFound.title' } },
    ]),
  },
]));
