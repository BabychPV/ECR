import { PermitTypesPermission } from '@/features/permits/permitRights';

/**
 * Типізоване дерево маршрутів (`PR nav-arch #1`) — єдине джерело правди про
 * шлях, лейбл, право доступу й показ у навбарі кожного маршруту застосунку.
 *
 * ⛔ До цього шлях `'/admin/templates'` жив у ДВОХ місцях одночасно:
 * рядковим літералом у `children` `createBrowserRouter` (`router.tsx`) і
 * окремим рядковим літералом у масиві `Items` навбару (`AppLayout.tsx`).
 * Розійтися їм заважала лише пильність людини — жоден тест і жоден `tsc` не
 * перевіряє, що два незалежні рядки лишаються однаковими. Тепер обидва місця
 * читають `path` з ОДНОГО запису нижче.
 *
 * ⚠ Призначення на майбутнє (щоб не збирати цей реєстр по другому разу):
 * - **breadcrumbs (`PR #3`)** читають `handle` через `useMatches()` —
 *   `handle` тут навмисно сумісний із формою, яку React Router 7 передає в
 *   об'єкт маршруту (`RouteObject.handle: unknown`, довільна прикладна
 *   метадані — читається типізовано лише на споживачі, бо бібліотека його не
 *   типізує).
 * - **рольові гарди (`PR #4`)** читають `handle.permission` — те саме поле,
 *   яким сьогодні керується показ пункту в навбарі (`can(me, permission)`).
 * - **навбар (ця картка)** читає `showInNav`, а не тримає власний перелік.
 *   ✎ UI-12: порядок і групи пунктів на екрані задає `navGroups` у кінці
 *   файла (за макетом), а не порядок оголошення.
 *
 * ⛔ `PR #1` свідомо НЕ генерував саме дерево `createBrowserRouter` вкладеним
 * — лишав `router.tsx` пласким списком дітей `AppLayout`, обіцяючи, що форма
 * вкладеності визначиться в `PR #2`. **`PR #2` (ця картка) це зробив**:
 * `router.tsx` тепер вкладає секцію `/admin/*` (`AdminLayout`) і секцію
 * `admin/templates/:id/*` (`TemplateVersionLayout`, версія + зв'язки одного
 * шаблону) під власні `<Route>` з `Outlet`. `relativePath()` нижче — форма
 * генерації дочірнього `path` для таких вкладених рівнів (`childPath()`
 * лишається для рівня одразу під `AppLayout`, де предок — корінь `/`).
 * Самі шляхи (`routes.X.path`) і так лишаються АБСОЛЮТНИМИ й НЕ змінились —
 * вкладеність міняє лише те, ЯК `router.tsx` монтує дерево `<Route>`, не
 * контракт цього реєстру.
 */

/**
 * Налаштування breadcrumb-крихти запису (`PR nav-arch #3`).
 *
 * ⚠ Не кожен рівень фізичної вкладеності `router.tsx` — це той рівень, який
 * людина хоче бачити у breadcrumbs. `admin-template-version-relations`,
 * наприклад, — фізичний СУСІД `admin-template-version` (`PR #2` свідомо не
 * вклав "зв'язки" під "версію" — обидва належать одному layout'у
 * `TemplateVersionLayout`, але як два незалежні листові маршрути), тому
 * `useMatches()` сам по собі НЕ дає ланцюжка «Шаблон / Версія / Зв'язки» —
 * лише «Шаблон / Зв'язки». `ancestorIds` — явний спосіб сказати «встав сюди
 * крихту ЦИХ записів реєстру перед моєю власною», не змінюючи саму
 * вкладеність маршрутів заради breadcrumbs.
 */
export interface RouteCrumbConfig {
  /**
   * Ids інших записів цього ж реєстру, чиї крихти вставляються ПЕРЕД
   * власною крихтою цього запису, у вказаному порядку. Кожен резолвиться
   * (статично чи динамічно) тими самими правилами, що й звичайний матч.
   */
  ancestorIds?: readonly string[];

  /**
   * Ім'я параметра `useParams()` цього маршруту (`id`, `versionId`, `code`),
   * чиє значення резолвер (`breadcrumbResolvers.ts`) перетворює на
   * людиночитну назву замість статичного `labelKey`. Без цього поля крихта
   * завжди статична (`t(labelKey)`).
   */
  resolveParam?: string;

  /** Який резолвер `breadcrumbResolvers.ts` читає кеш TanStack Query для {@link resolveParam}. */
  resolveWith?: 'templateName' | 'templateVersionLabel' | 'registryName' | 'documentKey' | 'projectCode'
    | 'methodologyName' | 'permitNumber' | 'permitTypeName' | 'reportDatasetName';

  /**
   * UI-32: ще одна крихта ПІСЛЯ власної — з кешу сторінки, не з реєстру
   * (документ: «Documents › DOC-… › Air emissions», де аркуш — у `?sheet=`).
   * Поки даних немає й запиту немає, крихти просто нема: вигаданої назви
   * аркуша (і назви аркуша, якого API не повернув) показувати не можна.
   */
  trailWith?: 'documentSheet';

  /**
   * UI-32: не ставити перед ланцюжком назву групи меню («Work › …»). Макет
   * (`screen-document.js`, `setCrumbs`) починає крихти документа з «Documents».
   */
  omitGroup?: boolean;

  /**
   * Явна ціль посилання крихти, якщо вона НЕ збігається з власним `pathname`
   * збігу.
   *
   * ✎ 2026-09-21 (`UI-09`). Тут стояло обґрунтування «вузол не має власної
   * сторінки, тож крихта веде на перелік шаблонів, а не в глухий кут». Глухого
   * кута більше немає — у `admin-template-section` з'явився індексний лист
   * (картка шаблону). Саме поле лишається потрібним (ціль крихти не завжди
   * збігається з `pathname`), а от його єдиний чинний виклик тепер тримається
   * не на цій причині, а на межі картки `UI-09` — див. коментар біля
   * `adminTemplateSection` нижче.
   */
  linkTo?: string;
}

/** Прикладна метадані маршруту, сумісна з `RouteObject.handle` React Router 7. */
export interface RouteHandle {
  /** Ключ каталогу рядків (`shared/i18n`) — назва пункту навбару/breadcrumb. */
  labelKey: string;

  /** Право (`sec.Permission.Code`), потрібне для показу пункту; без нього — доступно всім. */
  permission?: string;

  /**
   * Права, КОЖНЕ з яких саме по собі теж відкриває маршрут — «`permission`
   * АБО будь-яке з цих». Без `permission` поле не діє. Читати лише через
   * `canAccessRoute()` (`routeAccess.ts`), не порівнювати `permission` руками.
   *
   * ⚠ Окреме поле, а не `permission: string | string[]`: відмова
   * (`AccessDeniedPage`) і далі називає ОДНЕ право — те, що називає сервер у
   * своєму `403`, — а сторож `S-02` (`AuthScenarios.cs`) і далі бачить
   * значення `permission` рядковим літералом.
   *
   * ⛔ Не пиши тут приклад поля з лапками: `S-02` читає цей файл як текст,
   * разом із коментарями, і взяв би вміст лапок за право, якого немає в сіді.
   */
  alsoPermittedBy?: readonly string[];

  /**
   * Права, КОЖНЕ з яких потрібне ДОДАТКОВО до `permission` (або його
   * альтернатив з `alsoPermittedBy`) — «`permission` І всі ці». Без
   * `permission` поле не діє. Читати лише через `canAccessRoute()`.
   *
   * ⛔ A2 (приймальна №2): сторінка, що на старті ходить на ендпоінти з
   * РІЗНИМИ правами, відкривалася за одним із них — пункт є в меню, а сервер
   * відповідає 403 на інший запит. Сюди пишеться друге право сервера.
   */
  alsoRequires?: readonly string[];

  /** Ключ іконки навбару (`navIcons`, `src/shared/ui/navIcons.tsx`) — резолвиться в
   *  компонент inline SVG на споживачі (`AppLayout.tsx`, `NavLink leftSection`).
   *  Рядковий ключ, не сама іконка чи компонент: реєстр маршрутів і далі не
   *  залежить від форми рендера — заміна бібліотеки рендера не чіпає цей файл. */
  icon?: string;

  /**
   * Форма скелета `<Suspense>` МАРШРУТУ на час підвантаження чанка (`PR
   * nav-arch #6`, директива B3/C1: «skeleton у формі майбутнього layout'а»).
   *
   * ⛔ Не той самий тип, що `AsyncBoundary.SkeletonShape` (`shared/ui`) —
   * навмисно ОКРЕМИЙ союз, хоч і з двома спільними іменами: цей описує форму
   * ВСІЄЇ сторінки ще до того, як її код завантажився (заголовок + що під
   * ним), той — форму ОДНОГО запиту вже змонтованої сторінки. Об'єднати їх
   * означало б, що зміна вигляду одного стану вимагає узгодження двох
   * непов'язаних меж очікування.
   *
   * ⚠ Без поля (більшість записів) — маршрут отримує ЗАГАЛЬНИЙ скелет
   * (`AppLayout.tsx`, `GenericRouteSkeleton`), той самий, що existed до цієї
   * картки: відсутність поля — не регрес, а свідома межа картки (директива
   * просить представницьку вибірку маршрутів, не всі ~23).
   */
  skeletonShape?: 'table' | 'form' | 'dashboard';

  /** Breadcrumb-специфічні налаштування (`PR nav-arch #3`). Без цього поля
   *  крихта — просто статичний `t(labelKey)`, без резолву й без ін'єкції
   *  логічних предків. */
  crumb?: RouteCrumbConfig;

  /**
   * Параметри шляху, що мусять бути цілим числом (`R-19`/`X-09`).
   *
   * ⛔ React Router 7 не звужує сегмент регуляркою: `/documents/abc` зіставлявся
   * з `/documents/:id`, сторінка робила `Number('abc')` і йшла трьома запитами
   * на `…/NaN`, а людина бачила «HTTP 404 · HTTP-404». Такий шлях — просто
   * неіснуюча сторінка, і `AppLayout` показує на ньому «Сторінку не знайдено»,
   * не монтуючи сторінку (тобто без жодного запиту).
   */
  numericParams?: readonly string[];

  /**
   * Ключ рядка-пояснення під заголовком сторінки (UI-11, `KIT.md` §6.4
   * `PageHeader.subtitle`): одним реченням людською мовою, що тут і що з цим
   * робити. Читає `RouteGuard` і передає `PageHeader` контекстом
   * (`shared/ui/pageDescription.ts`), тож сторінки самі нічого не передають.
   * Без поля пояснення немає (`D15-06`: елемент без даних не малюється).
   */
  descriptionKey?: string;
}

/** Один запис дерева маршрутів. */
export interface RouteEntry {
  /** Стабільний ідентифікатор запису (не адреса) — для пошуку в реєстрі. */
  id: string;

  /** Абсолютний шлях від кореня (`/admin/templates/:id/versions/:versionId`). */
  path: string;

  /** Метадані для навбару/breadcrumbs/гардів. */
  handle: RouteHandle;

  /** Показувати пунктом навбару. За замовчуванням — ні (глибокі/деталь-маршрути). */
  showInNav?: boolean;
}

/**
 * Реєстр маршрутів.
 *
 * ⚠ Пункти навбару — записи з `showInNav: true`; їхні групи й порядок на
 * екрані — `navGroups` нижче (UI-12, за макетом), `AppLayout.tsx` власного
 * переліку не тримає.
 */
export const routes = {
  home: {
    id: 'home',
    path: '/',
    // ⚠ `skeletonShape: 'table'` (`PR nav-arch #6`) — перший маршрут, який
    // бачить КОЖЕН користувач після входу: перелік документів, форма
    // «заголовок + рядки» найпоказовіша саме тут.
    handle: { labelKey: 'nav.documents', icon: 'documents', descriptionKey: 'nav.documents.description', skeletonShape: 'table' },
    showInNav: true,
  },
  changePassword: {
    id: 'change-password',
    path: '/change-password',
    handle: { labelKey: 'password.title' },
  },
  adminTemplates: {
    id: 'admin-templates',
    path: '/admin/templates',
    // ⛔ `X-38`: перелік читається з `Template.View` (`ListTemplatesHandler`), як і
    // решта сторінок шаблонів нижче. Тут стояло `Template.Edit`: оператор із правом
    // перегляду бачив картку шаблону й версії, а сам перелік — «Requires Template.Edit».
    // Створення й нова версія на сторінці і так ховаються за `Template.Edit`.
    handle: { labelKey: 'nav.templates', permission: 'Template.View', icon: 'templates', descriptionKey: 'nav.templates.description' },
    showInNav: true,
  },
  // ⚠ Вузол вкладеності (`PR #2`, `TemplateVersionLayout`): `router.tsx`
  // передає цей `handle` самому layout-маршруту, і саме тут резолвиться
  // людиночитна НАЗВА ШАБЛОНУ для сегмента `:id`, спільного для версії й
  // зв'язків таблиць нижче (breadcrumbs, `PR #3`).
  //
  // ✎ 2026-09-21 (`UI-09`): тут стояло «не окрема сторінка — голий шлях
  // рендерить лише `Outlet`, без листа». Це більше НЕ так: у цього рівня
  // з'явився індексний лист — картка шаблону (`TemplateCardPage`,
  // `router.tsx`). Запис другим рядком реєстру він не отримав навмисно:
  // `routeConfig.test.ts` стереже унікальність шляхів, а шлях листа — рівно
  // цей.
  //
  // ✎ 2026-09-21: `crumb.linkTo: '/admin/templates'` знято. Він вів крихту з
  // назвою шаблону на ПЕРЕЛІК, бо на самому сегменті сторінки не було. Тепер
  // там картка, і крихта веде туди, куди вказує її власний `pathname` —
  // перелік на рівень вище й так є окремою крихтою «Templates» поруч
  // (`Breadcrumbs.test.tsx`, «крихта з назвою шаблону веде на КАРТКУ»).
  adminTemplateSection: {
    id: 'admin-template-section',
    path: '/admin/templates/:id',
    handle: {
      labelKey: 'nav.templates',
      // ⛔ Право — те, що сервер вимагає для ЧИТАННЯ шаблону (`Template.View`,
      // `GetTemplateStructureHandler`). Без нього гард пропускав рендер, і
      // користувач без права бачив шапку сторінки з двома сирими 403 під нею
      // замість сторінки відмови з назвою права (UX-прохід 2026-09-24).
      permission: 'Template.View',
      crumb: {
        ancestorIds: ['admin-templates'],
        resolveParam: 'id',
        resolveWith: 'templateName',
      },
      // ⚠ L9-14: оголошено на вузлі секції, бо лист картки — індексний і без
      // `handle`; `AppLayout` перевіряє `numericParams` усіх збігів, не лише листа.
      numericParams: ['id'],
    },
  },
  adminTemplateVersion: {
    id: 'admin-template-version',
    path: '/admin/templates/:id/versions/:versionId',
    handle: {
      labelKey: 'version.title',
      permission: 'Template.View',
      crumb: { resolveParam: 'versionId', resolveWith: 'templateVersionLabel' },
      numericParams: ['id', 'versionId'],
      // ⚠ `skeletonShape: 'form'` (`PR nav-arch #6`) — найглибший (3 рівні)
      // представницький маршрут: сама сторінка вже позначає власний
      // `AsyncBoundary` як `skeleton="form"` (структура версії — аркуші й
      // таблиці, не однорідний перелік рядків).
      skeletonShape: 'form',
    },
  },
  adminTemplateVersionRelations: {
    id: 'admin-template-version-relations',
    path: '/admin/templates/:id/versions/:versionId/relations',
    // ⚠ `ancestorIds: ['admin-template-version']` — цей лист є ФІЗИЧНИМ
    // СУСІДОМ `admin-template-version` у `router.tsx` (обидва — прямі діти
    // `TemplateVersionLayout`), не його нащадком, тож `useMatches()` сам не
    // дає крихти версії для цього маршруту. Без цього поля людина бачила б
    // «Шаблон / Зв'язки» замість «Шаблон / Версія / Зв'язки» — саме той
    // четвертий рівень, на якому директива вимагає перевірити усічення.
    handle: {
      labelKey: 'tables.relationsTitle',
      permission: 'Template.View',
      crumb: { ancestorIds: ['admin-template-version'] },
      numericParams: ['id', 'versionId'],
    },
  },
  adminRegistries: {
    id: 'admin-registries',
    path: '/admin/registries',
    handle: { labelKey: 'nav.registries', permission: 'Registry.View', icon: 'registries', descriptionKey: 'nav.registries.description' },
    showInNav: true,
  },
  // ФВ-8.12: дані довідника — табличний редактор (`features/registries/rc812`).
  adminRegistryData: {
    id: 'admin-registry-data',
    path: '/admin/registries/:code/entries',
    handle: {
      labelKey: 'registries.data.title',
      // Читання рядків — `Registry.View`; правка — `Registry.EditData` усередині сторінки.
      permission: 'Registry.View',
      crumb: {
        ancestorIds: ['admin-registries'],
        resolveParam: 'code',
        resolveWith: 'registryName',
      },
    },
  },
  adminRegistryDefinition: {
    id: 'admin-registry-definition',
    path: '/admin/registries/:code/definition',
    handle: {
      labelKey: 'registries.constructor',
      // Читання визначення — `Registry.View` (`RegistryDefinitionHandlers`).
      permission: 'Registry.View',
      crumb: {
        ancestorIds: ['admin-registries'],
        resolveParam: 'code',
        resolveWith: 'registryName',
      },
    },
  },
  adminRegistryComposition: {
    id: 'admin-registry-composition',
    path: '/admin/registries/:code/composition',
    handle: {
      labelKey: 'registries.rc816.title',
      // Читання — `Registry.View` (`GET …/rows`); правка вимагає `Registry.EditData`, і без нього
      // сторінка лише показує (ФВ-8.16).
      permission: 'Registry.View',
      crumb: {
        ancestorIds: ['admin-registries'],
        resolveParam: 'code',
        resolveWith: 'registryName',
      },
    },
  },
  // RT-25: вплив правки довідника — документи відкритих періодів і перерахунок зачеплених.
  adminRegistryImpact: {
    id: 'admin-registry-impact',
    path: '/admin/registries/:code/impact',
    handle: {
      labelKey: 'registries.impact.title',
      // Перелік — `Registry.View` + `Calculation.View` у проєкті документа (`GetRegistryImpactHandler`);
      // перерахунок — `Calculation.Recalculate` усередині сторінки.
      permission: 'Registry.View',
      crumb: {
        ancestorIds: ['admin-registries'],
        resolveParam: 'code',
        resolveWith: 'registryName',
      },
    },
  },
  // Permits (PM-06): пункт меню одразу після «Registries». Каркас без API; право читання — те саме,
  // що в довідників (перміт — розширення механізму довідників, README макета §2).
  adminPermits: {
    id: 'admin-permits',
    path: '/admin/permits',
    handle: { labelKey: 'nav.permits', permission: 'Registry.View', icon: 'permits', descriptionKey: 'nav.permits.description' },
    showInNav: true,
  },
  // ⚠ Статичні `/admin/permits/{types,lists,bindings}` оголошені ДО `/admin/permits/:id`: у реєстрі
  // порядок не важливий (React Router ранжує статичний сегмент вище за параметр), але так читається
  // і так його перевіряє `routeConfig.test.ts`.
  adminPermitTypes: {
    id: 'admin-permit-types',
    path: '/admin/permits/types',
    handle: {
      labelKey: 'permits.types.title',
      // PM-06b: глядачу розділ типів ні до чого. Значення — `features/permits/permitRights.ts`.
      permission: PermitTypesPermission,
      descriptionKey: 'permits.types.description',
      crumb: { ancestorIds: ['admin-permits'] },
    },
  },
  adminPermitTypeEditor: {
    id: 'admin-permit-type-editor',
    path: '/admin/permits/types/:code',
    handle: {
      labelKey: 'permits.typeEditor.title',
      permission: PermitTypesPermission,
      crumb: { ancestorIds: ['admin-permits', 'admin-permit-types'], resolveParam: 'code', resolveWith: 'permitTypeName' },
    },
  },
  adminPermitLists: {
    id: 'admin-permit-lists',
    path: '/admin/permits/lists',
    handle: {
      labelKey: 'permits.lists.title',
      permission: 'Registry.View',
      descriptionKey: 'permits.lists.description',
      crumb: { ancestorIds: ['admin-permits'] },
    },
  },
  // Групи типів дозволів: читання - `Registry.View` (як списки); керування (кнопки) - `Permit.EditType`, перевіряє екран.
  adminPermitGroups: {
    id: 'admin-permit-groups',
    path: '/admin/permits/groups',
    handle: {
      labelKey: 'permits.groups.title',
      permission: 'Registry.View',
      descriptionKey: 'permits.groups.description',
      crumb: { ancestorIds: ['admin-permits'] },
    },
  },
  adminPermitBindings: {
    id: 'admin-permit-bindings',
    path: '/admin/permits/bindings',
    handle: {
      labelKey: 'permits.bindings.title',
      permission: 'Registry.View',
      descriptionKey: 'permits.bindings.description',
      crumb: { ancestorIds: ['admin-permits'] },
    },
  },
  adminPermitBinding: {
    id: 'admin-permit-binding',
    path: '/admin/permits/bindings/:id',
    handle: {
      labelKey: 'permits.binding.title',
      permission: 'Registry.View',
      crumb: { ancestorIds: ['admin-permits', 'admin-permit-bindings'] },
    },
  },
  // Структура НАВ (N2): дерево регіон › район › майданчик › обладнання › НАВ; читання - `Registry.View`, правки - `Registry.EditData` (екран).
  adminPermitNae: {
    id: 'admin-permit-nae',
    path: '/admin/permits/nae',
    handle: {
      labelKey: 'permits.nae.title',
      permission: 'Registry.View',
      descriptionKey: 'permits.nae.description',
      crumb: { ancestorIds: ['admin-permits'] },
    },
  },
  adminPermit: {
    id: 'admin-permit',
    path: '/admin/permits/:id',
    handle: {
      labelKey: 'permits.detail.title',
      permission: 'Registry.View',
      crumb: { ancestorIds: ['admin-permits'], resolveParam: 'id', resolveWith: 'permitNumber' },
    },
  },
  adminPermitImport: {
    id: 'admin-permit-import',
    path: '/admin/permits/:id/import',
    handle: {
      labelKey: 'permits.air.import.title',
      permission: 'Registry.View',
      crumb: { ancestorIds: ['admin-permits', 'admin-permit'] },
    },
  },
  adminMethodologies: {
    id: 'admin-methodologies',
    path: '/admin/methodologies',
    handle: { labelKey: 'nav.methodologies', permission: 'Calculation.View', icon: 'methodologies', descriptionKey: 'nav.methodologies.description' },
    showInNav: true,
  },
  adminMethodologyVersions: {
    id: 'admin-methodology-versions',
    path: '/admin/methodologies/:id/versions',
    handle: {
      labelKey: 'methodologies.versionsTitle',
      permission: 'Calculation.View',
      numericParams: ['id'],
      // UI-32: «Configure › Methodologies › …» (макет `screens-data.js`).
      crumb: { ancestorIds: ['admin-methodologies'], resolveParam: 'id', resolveWith: 'methodologyName' },
    },
  },
  adminMethodologyScript: {
    id: 'admin-methodology-script',
    path: '/admin/methodologies/:id/versions/:vid/script',
    // ⚠ Лист — фізичний сусід `admin-methodology-versions` у `router.tsx`, не його нащадок; крихта «версії»
    // додається явно (`ancestorIds`), як у `admin-template-version-relations`.
    handle: {
      labelKey: 'methodologyScript.title',
      permission: 'Calculation.View',
      numericParams: ['id', 'vid'],
      crumb: { ancestorIds: ['admin-methodologies', 'admin-methodology-versions'] },
    },
  },
  adminUnits: {
    id: 'admin-units',
    path: '/admin/units',
    handle: { labelKey: 'nav.units', permission: 'Calculation.View', icon: 'units', descriptionKey: 'nav.units.description' },
    showInNav: true,
  },
  /** Звітні набори (RDS): стабільні вʼюхи `rpt.ds_<Код>` для зовнішніх звітів — перелік. */
  adminReportDatasets: {
    id: 'admin-report-datasets',
    path: '/admin/report-datasets',
    handle: {
      labelKey: 'nav.reportDatasets',
      permission: 'ReportDataset.View',
      icon: 'reportDatasets',
      descriptionKey: 'nav.reportDatasets.description',
    },
    showInNav: true,
  },
  /** Редактор звітного набору: джерела, матриця відповідностей, чернетка. Без `ReportDataset.Edit` — лише перегляд. */
  adminReportDataset: {
    id: 'admin-report-dataset',
    path: '/admin/report-datasets/:id',
    handle: {
      labelKey: 'reportDatasets.editor.title',
      permission: 'ReportDataset.View',
      crumb: { ancestorIds: ['admin-report-datasets'], resolveParam: 'id', resolveWith: 'reportDatasetName' },
      numericParams: ['id'],
      skeletonShape: 'form',
    },
  },
  /** Склад газу (D-610, людина 24.11: «Додай в бічній панелі пункт»): потоки, кейси, версії складу — власник ECR. */
  adminGasComposition: {
    id: 'admin-gas-composition',
    path: '/admin/gas-composition',
    handle: {
      labelKey: 'nav.gasComposition',
      permission: 'GasComposition.View',
      icon: 'gasComposition',
      descriptionKey: 'nav.gasComposition.description',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  /**
   * Зовнішні розрахунки (✎ integ-calc-pi-4, DESIGN calc-universal-pi §7): потоки з зовнішнього джерела — налаштування,
   * ланцюг стану, періоди. Колишній маршрут `/admin/flaring` — лише редирект сюди (`FlaringPage`).
   */
  adminExternalCalculations: {
    id: 'admin-external-calculations',
    path: '/admin/external-calculations',
    handle: {
      labelKey: 'nav.externalCalculations',
      permission: 'Calculation.View',
      icon: 'flaring',
      descriptionKey: 'nav.externalCalculations.description',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  adminSecurity: {
    id: 'admin-security',
    path: '/admin/security',
    // ⚠ `skeletonShape: 'table'` (`PR nav-arch #6`) — представник маршруту
    // ЗА ПРАВОМ (контраст із `home`/`myGroups` нижче, доступними всім):
    // вкладки `SecurityPage` (ролі/гранти/користувачі) усі рендерять
    // таблицю під заголовком одразу після переходу.
    handle: {
      labelKey: 'nav.security',
      permission: 'Security.ManageRoles',
      icon: 'security',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  /**
   * ✎ Projects (макет `projects-documents-1108.html`, людина 08.11: «так макет хороший»; «проджект перенеси в розділ
   * work»): ОДИН пункт «Projects» замість «Periods» і «Project settings». Проєкт — це звітний рік: його місяці
   * (вкладка Periods), налаштування (Settings) і життєвий цикл (Lifecycle). Старі адреси `/admin/periods` і
   * `/admin/projects` ведуть сюди (`router.tsx`, `LegacyProjectRedirect`).
   *
   * ⛔ Право — `Period.Configure`, те саме, що мали обидва колишні пункти (було `Period.Manage` — права з такою
   * назвою в каталозі немає, директива №09 `S-02`); кожна дія далі перевіряє своє право й грант Manage.
   * ⚠ Іконка — та сама, що в Periods: нова означала б правку `shared/ui/navIcons.tsx` (там працює інша сесія).
   */
  projects: {
    // ⚠ Не «projects»: такий літерал у масиві збігається з ключем кешу проєктів і червонить його сторож (L8-10).
    id: 'project-list',
    path: '/projects',
    handle: {
      labelKey: 'nav.projects',
      permission: 'Period.Configure',
      icon: 'periods',
      descriptionKey: 'nav.projects.description',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  /** Проєкт: шапка й вкладки (`ProjectLayout`); крихта — код проєкту з кешу переліку. */
  projectDetail: {
    id: 'project-detail',
    path: '/projects/:id',
    handle: {
      labelKey: 'nav.projects',
      permission: 'Period.Configure',
      numericParams: ['id'],
      crumb: { ancestorIds: ['project-list'], resolveParam: 'id', resolveWith: 'projectCode' },
    },
  },
  projectPeriods: {
    id: 'project-periods',
    path: '/projects/:id/periods',
    handle: { labelKey: 'projects.tab.periods', permission: 'Period.Configure', numericParams: ['id'] },
  },
  // ✎ 24.11 (рішення людини «Одна таблиця шаблонів»): колишня Settings — дві вкладки; `/projects/:id/settings`
  // лишається перенаправленням на Templates (`router.tsx`, `LegacyProjectTabRedirect`).
  projectTemplates: {
    id: 'project-templates',
    path: '/projects/:id/templates',
    handle: { labelKey: 'projects.tab.templates', permission: 'Period.Configure', numericParams: ['id'] },
  },
  projectLifecycle: {
    id: 'project-lifecycle',
    path: '/projects/:id/lifecycle',
    handle: { labelKey: 'projects.tab.lifecycle', permission: 'Period.Configure', numericParams: ['id'] },
  },
  projectGeneral: {
    id: 'project-general',
    path: '/projects/:id/general',
    handle: { labelKey: 'projects.tab.general', permission: 'Period.Configure', numericParams: ['id'] },
  },
  projectStandIns: {
    id: 'project-stand-ins',
    path: '/projects/:id/stand-ins',
    handle: { labelKey: 'projects.tab.standIns', permission: 'Period.Configure', numericParams: ['id'] },
  },
  adminSources: {
    id: 'admin-sources',
    path: '/admin/sources',
    // ⚠ `Integration.View` АБО `Integration.Manage` — так само, як сервер
    // пускає до `GET /api/v1/data-sources`, і відмова називає `View`, як і
    // серверний `403`. Лише з `View` сторінка показує з'єднання без дій, а
    // таблиця сутностей збору (`/api/v1/sources`, лише `Manage`) — відмову.
    handle: {
      labelKey: 'nav.sources',
      descriptionKey: 'nav.sources.description',
      permission: 'Integration.View',
      alsoPermittedBy: ['Integration.Manage'],
      icon: 'sources',
    },
    showInNav: true,
  },
  /**
   * «Граф залежностей» (`B179 L5`): які документи читають дані яких документів-джерел, рівні порядку обчислення,
   * докази ребер, цикли й перемикачі зв'язок джерел. ⚠ Право — `Calculation.ManageSourceBinding`, те саме, що вимагають
   * `GET /api/v1/dependency-graph` і `/document-sources` на сервері (з вбудованих ролей — лише SystemAdministrator).
   */
  adminDependencyGraph: {
    id: 'admin-dependency-graph',
    path: '/admin/dependency-graph',
    handle: {
      labelKey: 'nav.dependencyGraph',
      descriptionKey: 'nav.dependencyGraph.description',
      permission: 'Calculation.ManageSourceBinding',
      icon: 'dependencyGraph',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  adminMapping: {
    id: 'admin-mapping',
    path: '/admin/mapping',
    handle: { labelKey: 'nav.mapping', permission: 'Integration.Manage', icon: 'mapping', descriptionKey: 'nav.mapping.description' },
    showInNav: true,
  },
  /**
   * Редактор конвеєра даних (`ФВ-14.3`, область 9; `B21` §7). Право — те саме,
   * що й у перегляду мапінгу: конвеєр читає `/api/v1/sources` і перегляд
   * мапінгу, а обидва сервер віддає лише з `Integration.Manage`.
   */
  /**
   * «Дані з PI» (`D-463`): уже зібрані точки сутності збору — графік за вікно до року, сирі точки, покриття і
   * події «чому не лягло в документи». ⚠ `Integration.View` АБО `Integration.Manage` — та сама межа, що в
   * журналу прогонів і покриття на сервері (`RawDataHandler`): хто бачить, що і коли збір приніс, бачить і значення.
   */
  adminPiData: {
    id: 'admin-pi-data',
    path: '/admin/pi-data',
    handle: {
      labelKey: 'nav.piData',
      descriptionKey: 'nav.piData.description',
      permission: 'Integration.View',
      alsoPermittedBy: ['Integration.Manage'],
      icon: 'piData',
    },
    showInNav: true,
  },
  adminPipeline: {
    id: 'admin-pipeline',
    path: '/admin/pipeline',
    handle: { labelKey: 'nav.pipeline', permission: 'Integration.Manage', icon: 'pipeline' },
    showInNav: true,
  },
  adminJobs: {
    id: 'admin-jobs',
    path: '/admin/jobs',
    handle: { labelKey: 'nav.jobs', permission: 'System.ViewHealth', icon: 'jobs', descriptionKey: 'nav.jobs.description' },
    showInNav: true,
  },
  /**
   * Огляд звітної кампанії періоду (`BE-22`): хто її затримує.
   *
   * ⛔ Право — `Report.ViewCampaign`, те саме, що вимагає
   * `GetCampaignSummaryHandler`. Воно окреме й небезпечне (`Q15-07`): екран
   * показує ВСІ проєкти періоду, не звужуючи їх грантами.
   */
  adminCampaign: {
    id: 'admin-campaign',
    path: '/admin/campaign',
    handle: {
      labelKey: 'nav.campaign',
      permission: 'Report.ViewCampaign',
      icon: 'campaign',
      skeletonShape: 'table',
    },
    showInNav: true,
  },
  adminAudit: {
    id: 'admin-audit',
    path: '/admin/audit',
    handle: { labelKey: 'nav.audit', permission: 'Security.ViewAudit', icon: 'audit', descriptionKey: 'nav.audit.description' },
    showInNav: true,
  },
  // ⛔ Екрана не було, і знахідки нічної перевірки були недосяжні з продукту
  // взагалі: `aud.ConsistencyIssue` не читав ні ендпоінт, ні клієнт — видно
  // було лише КІЛЬКІСТЬ за типом (лічильник `ecr.consistency.issues`).
  //
  // ⚠ Право — `System.ViewHealth`, те саме, що в `adminJobs`/`adminHealth`, а
  // не `Security.ViewAudit`: таблиця лежить у схемі `aud`, але відповідає на
  // питання «що в даних зламано», а не «хто змінив це число».
  adminConsistency: {
    id: 'admin-consistency',
    path: '/admin/consistency',
    handle: { labelKey: 'nav.consistency', permission: 'System.ViewHealth', icon: 'consistency', descriptionKey: 'nav.consistency.description' },
    showInNav: true,
  },
  adminUiStrings: {
    id: 'admin-ui-strings',
    path: '/admin/ui-strings',
    handle: { labelKey: 'nav.uiStrings', permission: 'System.ManageLocalization', icon: 'uiStrings', descriptionKey: 'nav.uiStrings.description' },
    showInNav: true,
  },
  /**
   * Канали, правила й журнал доставок сповіщень (`BE-33`, рішення 2.3
   * директиви №15).
   *
   * ⚠ Право — `System.ManageNotifications` (те саме, що вимагають
   * `NotificationChannelsController` і `NotificationRulesController`): екран
   * не лише показує, хто й що отримує, а й заводить канали з секретами.
   */
  adminNotifications: {
    id: 'admin-notifications',
    path: '/admin/notifications',
    handle: {
      labelKey: 'nav.notifications',
      permission: 'System.ManageNotifications',
      icon: 'notifications',
    },
    showInNav: true,
  },
  adminHealth: {
    id: 'admin-health',
    path: '/admin/health',
    // ⚠ `skeletonShape: 'dashboard'` (`PR nav-arch #6`) — єдиний маршрут
    // застосунку, що показує сітку карток (`SimpleGrid`), а не таблицю чи
    // форму: саме тут стався `A7-04` (порожній дашборд ≠ здорова система),
    // тож представницький вибір для цього PR навмисно включає його.
    handle: {
      labelKey: 'nav.health',
      descriptionKey: 'nav.health.description',
      permission: 'System.ViewHealth',
      icon: 'health',
      skeletonShape: 'dashboard',
    },
    showInNav: true,
  },

  // ⛔ БЕЗ права — і це не пропуск. Пункт відповідає на «чому в мене порожні
  // екрани», тобто потрібен саме тому, у кого прав немає (`H-21`). Закрити
  // його правом означало б показувати відповідь лише тим, хто й так знає.
  // (Перенесено з коментаря `AppLayout.tsx` без зміни суті.)
  myGroups: {
    id: 'my-groups',
    path: '/my-groups',
    // ⚠ `skeletonShape: 'table'` (`PR nav-arch #6`) — представник маршруту
    // БЕЗ права (контраст із `adminSecurity` вище): доступний усім, і саме
    // тому вибірка мала включати хоч один такий маршрут.
    handle: { labelKey: 'nav.myGroups', icon: 'myGroups', descriptionKey: 'nav.myGroups.description', skeletonShape: 'table' },
    showInNav: true,
  },

  // Довідка користувача (`docs/user/guide/**`): кнопка «?» у шапці відкриває її в
  // новій вкладці мовою інтерфейсу й на розділі поточного екрана (`helpSections.ts`).
  // Без права: довідка даних не містить, розділи `aNN` лише сховані від неадмінів.
  help: {
    id: 'help',
    path: '/help/:lang/:section',
    handle: { labelKey: 'help.title' },
  },

  documentDetail: {
    id: 'document-detail',
    // ⚠ `documents.title` — загальна назва («Documents»), не бізнес-ключ
    // конкретного документа: цей запис лише заявляє МАРШРУТ у реєстрі.
    // Резолв динамічного сегмента (`:id` → бізнес-ключ із кешу запиту) —
    // задача breadcrumbs-резолвера (`PR #3`), не цієї картки.
    path: '/documents/:id',
    // UI-32: «Documents › DOC-… › аркуш» (макет `screen-document.js`): назва — бізнес-ключ
    // із кешу сторінки, аркуш — з її ж переліку таблиць.
    handle: {
      labelKey: 'documents.title',
      numericParams: ['id'],
      crumb: { ancestorIds: ['home'], resolveParam: 'id', resolveWith: 'documentKey', trailWith: 'documentSheet', omitGroup: true },
    },
  },
  documentResults: {
    id: 'document-results',
    // CALC-RESULTS: усі розраховані числа документа за рік, місяці поруч.
    path: '/documents/:id/results',
    handle: {
      labelKey: 'calcResults.title',
      permission: 'Calculation.View',
      numericParams: ['id'],
      crumb: { ancestorIds: ['home', 'document-detail'], omitGroup: true },
    },
  },
} as const satisfies Record<string, RouteEntry>;

/** Усі записи реєстру як масив (порядок — порядок оголошення вище). */
export const routeList: RouteEntry[] = Object.values(routes);

/** Пункти навбару — підмножина реєстру з `showInNav: true`, у порядку оголошення. */
export const navRoutes: RouteEntry[] = routeList.filter((route) => route.showInNav === true);

/** Група бічного меню (UI-12): підпис групи — ключ каталогу, пункти — у порядку показу. */
export interface NavGroup {
  readonly id: 'work' | 'configure' | 'interfaces' | 'reports' | 'access' | 'operate';
  readonly labelKey: string;
  readonly routes: readonly RouteEntry[];
}

/**
 * Групи бічного меню й порядок пунктів у них (UI-12) — за гібридним макетом
 * (`docs/design/hybrid/kit.js`, `GROUPS`; `order` екранів у `screens-*.js`):
 * Work · Configure · Access · Operate.
 *
 * ⚠ Пункти, яких у макеті немає (`Reporting campaign`, `Data pipeline`,
 * `Notifications`), стоять В КІНЦІ своєї групи: порядок пунктів макета
 * всередині групи лишається дослівним. Кампанія — у Work (робота з
 * документами періоду), конвеєр — у Configure поруч із мапінгом (те саме
 * право), сповіщення — в Operate.
 *
 * ⛔ Кожен пункт `showInNav: true` — рівно в одній групі
 * (`routeConfig.test.ts`): пункт поза групами зник би з меню мовчки.
 */
export const navGroups: readonly NavGroup[] = [
  // ✎ Projects (людина 08.11: «проджект перенеси в розділ work»): Documents, Projects, Reporting campaign.
  { id: 'work', labelKey: 'nav.group.work', routes: [routes.home, routes.projects, routes.adminCampaign] },
  {
    id: 'configure',
    labelKey: 'nav.group.configure',
    routes: [
      routes.adminTemplates,
      routes.adminRegistries,
      routes.adminPermits,
      routes.adminMethodologies,
      routes.adminUnits,
      routes.adminGasComposition,
      routes.adminDependencyGraph,
      // ✎ integ-calc-pi-4: «Зовнішні розрахунки» (раніше «Факели») — у кінці групи.
      routes.adminExternalCalculations,
    ],
  },
  // ✎ людина 08.12: «Data pipeline, PI data і подібне це інтерфейси»; Report datasets — окрема група звітів.
  {
    id: 'interfaces',
    labelKey: 'nav.group.interfaces',
    routes: [routes.adminSources, routes.adminMapping, routes.adminPipeline, routes.adminPiData],
  },
  { id: 'reports', labelKey: 'nav.group.reports', routes: [routes.adminReportDatasets] },
  // ✎ людина 25.11: «my groups перенеси в секюріті бо не логічно» — My groups у Access після Security (маршрут /my-groups без змін).
  { id: 'access', labelKey: 'nav.group.access', routes: [routes.adminSecurity, routes.myGroups] },
  {
    id: 'operate',
    labelKey: 'nav.group.operate',
    routes: [
      routes.adminJobs,
      routes.adminAudit,
      routes.adminConsistency,
      routes.adminUiStrings,
      routes.adminHealth,
      routes.adminNotifications,
    ],
  },
];

/**
 * Шлях запису як дочірній маршрут `createBrowserRouter` (без кореневого `/`).
 *
 * ⚠ Реєстр тримає АБСОЛЮТНІ шляхи (те, що приймає `<Link to>` і чого чекає
 * `useMatches()`), а `router.tsx` монтує кожен запис дитиною маршруту `/`
 * (`AppLayout`), де React Router очікує ВІДНОСНИЙ сегмент без провідного
 * `/`. Одна функція замість ручного `.slice(1)` у кожному місці виклику.
 */
export function childPath(route: RouteEntry): string {
  return route.path.startsWith('/') ? route.path.slice(1) : route.path;
}

/**
 * Шлях запису відносно СЕГМЕНТА-ПРЕДКА, для вкладених `<Route>` (`PR nav-arch #2`).
 *
 * ⚠ Це форма генерації, яку `PR #1` свідомо залишив невирішеною (див.
 * коментар вище: «саме там форма генерації природно визначиться разом із
 * вкладеністю»). `childPath()` знімає лише кореневий `/` (шлях лишається
 * плоским, монтується одразу під `AppLayout`); тут — те саме, але відносно
 * будь-якого проміжного layout-маршруту (`admin`, `admin/templates/:id`),
 * бо React Router 7 очікує, що `path` дочірнього `<Route>` НЕ повторює
 * сегмент, який уже зіставив батько (`admin/templates` дитиною `admin` —
 * подвійне зіставлення й неробочий маршрут, а не просто зайвий рядок).
 *
 * ⛔ Не приймає рядок «як є» без перевірки префікса: якщо шлях запису не
 * починається з `${parentPath}/`, це ознака, що запис змонтовано під не тим
 * предком (помилка виклику, не рантайм користувача) — кидає одразу, а не
 * мовчки повертає повний шлях (мовчазна поведінка тут замаскувала б саме ту
 * розбіжність реєстру й дерева, від якої весь реєстр і рятує).
 */
export function relativePath(route: RouteEntry, parentPath: string): string {
  const full = childPath(route);
  const prefix = parentPath.endsWith('/') ? parentPath : `${parentPath}/`;

  if (!full.startsWith(prefix)) {
    throw new Error(
      `relativePath: шлях '${route.path}' не починається з предка '${parentPath}' — запис змонтовано не там, де його оголошено.`,
    );
  }

  return full.slice(prefix.length);
}
