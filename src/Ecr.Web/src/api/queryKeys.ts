/**
 * Фабрика ключів TanStack Query (`PR nav-arch #1`).
 *
 * ⛔ До цієї фабрики ключі писались рядковими літералами прямо в компоненті:
 * `['template-version', id]` в одному файлі, `['template-versions', id]` (інша
 * форма того самого слова) у сусідньому — і жоден `tsc`/лінт цього не ловить,
 * бо масив рядків типізується як `unknown[]`. Розбіжність написання рахується
 * TanStack Query як РІЗНІ записи кешу: інвалідація за одним ключем мовчки не
 * зачіпає інший, і побічний ефект — засталі дані після мутації — виявляється
 * лише вручну, клацанням, а не тестом.
 *
 * **Форма.** Кожен домен — це вкладений об'єкт, перший елемент масиву завжди
 * рядок домену (`'templates'`, `'registries'`, `'methodologies'`). Це не
 * косметика: `queryClient.invalidateQueries({queryKey})` зіставляє КОЖЕН
 * запит, чий ключ починається з переданого масиву (префіксний збіг). Тобто
 * `templates.all()` (`['templates']`) інвалідовує геть усе під доменом —
 * перелік, версії, матрицю доступу, diff — одним викликом, а вузький
 * `templates.version(id)` не зачіпає інших версій і сусідні домени.
 *
 * ⚠ Кожна функція повертає `as const` кортеж, а не масив: без цього TanStack
 * Query бачить `string[]`, і другий рівень (`invalidateQueries` проти
 * `useQuery`) не звіряється типом узагалі — саме та діра, що дозволяла
 * розбіжне написання вище.
 */

/** Домен `templates`: перелік шаблонів, версії, їх похідні (diff, матриця доступу). */
const templates = {
  /** Префікс усього домену — для «знести все й перечитати» після грубих змін. */
  all: () => ['templates'] as const,

  /** `GET /api/v1/templates` — перелік шаблонів. */
  list: () => ['templates', 'list'] as const,

  /**
   * `GET /api/v1/templates/{templateId}/versions` — версії ОДНОГО шаблону.
   *
   * ⚠ Множина «versionsOf», а не «version»: це геть інша сутність, ніж
   * {@link templates.version} нижче — перелік версій шаблону проти однієї
   * конкретної версії. Змішати їх в один рядок (як робив старий код:
   * `'template-versions'` і `'template-version'`, різниця в одну літеру) —
   * саме та розбіжність, заради якої існує ця фабрика.
   *
   * ⚠ `templateId` приймає й `undefined` (`ExpressionsPage`: перший шаблон
   * переліку ще не завантажився) — той самий стан, що й старий рядковий
   * ключ ніс мовчки. Запит вимкнений (`enabled`), доки значення не відоме;
   * ключ лишається стабільним, а не змінює форму між рендерами.
   */
  versionsOf: (templateId: number | undefined) => ['templates', 'versionsOf', templateId] as const,

  /** Префікс {@link templates.versionsOf} для БУДЬ-ЯКОГО шаблону одразу. */
  allVersionsOf: () => ['templates', 'versionsOf'] as const,

  /**
   * `GET /api/v1/templates/versions?ids=...` — версії ДЕКІЛЬКОХ шаблонів
   * одним запитом (`BR-07`, перелік `/admin/templates`).
   *
   * ⚠ Окремий запис, а НЕ префікс чи суфікс {@link templates.versionsOf}:
   * на `versionsOf(id)` спираються інші екрани, і інвалідація одного
   * шаблону не скидає весь пакет (і навпаки) — пакет інвалідовується явно
   * через {@link templates.allVersionsBatch}.
   */
  versionsBatch: (templateIds: readonly number[]) =>
    ['templates', 'versionsBatch', ...templateIds] as const,

  /** Префікс {@link templates.versionsBatch} для будь-якого набору шаблонів. */
  allVersionsBatch: () => ['templates', 'versionsBatch'] as const,

  /** `GET /api/v1/template-versions/{versionId}/structure` — одна версія. */
  version: (versionId: number) => ['templates', 'version', versionId] as const,

  /** `GET /api/v1/template-versions/{versionId}/publish-connections`: what a publication would connect to the methodologies. */
  publishConnections: (versionId: number) => ['templates', 'publishConnections', versionId] as const,

  /** `GET /api/v1/template-versions/{versionId}/tables/{tableId}/results`: results the month columns of a table can show. */
  tableResults: (versionId: number, tableId: number) => ['templates', 'tableResults', versionId, tableId] as const,

  /**
   * `GET /api/v1/template-versions/{versionId}/diff/{otherVersionId}`.
   *
   * ⚠ `otherVersionId` приймає `null` — доки людина не вписала другу версію
   * для порівняння, запит вимкнений (`enabled`), але ключ мусить лишатися
   * стабільним, а не змінювати форму між рендерами.
   */
  versionDiff: (versionId: number, otherVersionId: number | null) =>
    ['templates', 'versionDiff', versionId, otherVersionId] as const,

  /** `GET /api/v1/template-versions/{versionId}/access-matrix`. */
  accessMatrix: (versionId: number) => ['templates', 'accessMatrix', versionId] as const,

  /**
   * `GET /api/v1/template-versions/{versionId}/styles` — усі стилі версії
   * (директива registry-lookup / cell-style, PR B1).
   */
  stylesOf: (versionId: number) => ['templates', 'stylesOf', versionId] as const,

  /**
   * `GET /api/v1/template-versions/{versionId}/header-fields` — поля шапки
   * документа версії (рівень усього документа, не таблиці; той самий
   * draft→publish контракт, що колонки, `W5.2`).
   */
  headerFieldsOf: (versionId: number) => ['templates', 'headerFieldsOf', versionId] as const,
};

/** Домен `registries`: перелік довідників, записи, опис (definition), історія. */
const registries = {
  all: () => ['registries'] as const,

  /** `GET /api/v1/registries` — перелік довідників. */
  list: () => ['registries', 'list'] as const,

  /**
   * `GET /api/v1/registries?includePermitHeaders=true` — цілі Lookup: перелік + шапки типів дозволів. Окремий ключ, бо
   * відповідь ІНША, ніж у `list()` (там `PRM_*` приховані); префікс `list` лишає спільну інвалідацію переліку.
   */
  lookupTargets: () => ['registries', 'list', 'lookupTargets'] as const,

  /** `GET /api/v1/registries?includePermitHeaders=true&documentId=` — цілі Lookup одного документа (право з ролі на проєкт). */
  documentLookupTargets: (documentId: number) => ['registries', 'list', 'lookupTargets', 'document', documentId] as const,

  /** `GET /api/v1/registries/{code}/entries`. */
  entries: (code: string) => ['registries', 'entries', code] as const,

  /** `GET /api/v1/registries/by-id/{id}` - відомості про поточну ціль Lookup, якої немає в переліку цілей («unlisted»). */
  target: (id: number) => ['registries', 'target', id] as const,

  /** `GET /api/v1/registries/{code}/definition`. */
  definition: (code: string) => ['registries', 'definition', code] as const,

  /** `GET /api/v1/registries/{code}/history`. */
  history: (code: string) => ['registries', 'history', code] as const,

  /** `GET /api/v1/registries/{code}/hierarchy` - рівні ієрархічного довідника (NAE plan N1). */
  hierarchy: (code: string) => ['registries', 'hierarchy', code] as const,


  /**
   * `GET /api/v1/registries/{code}/tree` - плаский список вузлів. Без параметрів - префікс для інвалідації всіх
   * варіантів дерева довідника (з виведеними / з пошуком); із параметрами - ключ одного запиту.
   */
  tree: (code: string, includeRetired?: boolean, q?: string) =>
    includeRetired === undefined
      ? (['registries', 'tree', code] as const)
      : (['registries', 'tree', code, { includeRetired, q: q ?? '' }] as const),
};

/** Домен `methodologies`: перелік, версії, вміст версії (формули, константи…). */
const methodologies = {
  all: () => ['methodologies'] as const,

  /** `GET /api/v1/methodologies` — перелік методологій. */
  list: () => ['methodologies', 'list'] as const,

  /** `GET /api/v1/methodologies/{methodologyId}/versions`. */
  versionsOf: (methodologyId: number) => ['methodologies', 'versionsOf', methodologyId] as const,

  /** Префікс {@link methodologies.versionsOf} для будь-якої методології. */
  allVersionsOf: () => ['methodologies', 'versionsOf'] as const,

  /** Обов'язкові вхідні колонки версії (директива «обов'язкові вхідні колонки методології»). */
  requiredInputs: (versionId: number) => ['methodologies', 'requiredInputs', versionId] as const,
  derivedInputs: (versionId: number) => ['methodologies', 'derivedInputs', versionId] as const,

  /** Золотий набір тестів версії (`ФВ-13.7`). */
  tests: (versionId: number) => ['methodologies', 'tests', versionId] as const,

  /** Прив'язки методології до колонок документів (`D-69`) — не версії. */
  bindings: (methodologyId: number) => ['methodologies', 'bindings', methodologyId] as const,

  /** `GET …/bindings/summary`; under the prefix of `bindings`, so a saved binding refreshes it too. */
  bindingSummary: (methodologyId: number) => ['methodologies', 'bindings', methodologyId, 'summary'] as const,

  /** `GET …/bindings` — one search or kind of the full list, in pages. */
  bindingList: (methodologyId: number, filter: { search: string; state: string | null; templateVersionId: number | null }) =>
    ['methodologies', 'bindings', methodologyId, 'list', filter] as const,

  /** Прапор «трасувати проміжні кроки» методології (`D-565`) — не версії. */
  traceSteps: (methodologyId: number) => ['methodologies', 'traceSteps', methodologyId] as const,
};

/**
 * Домен `table-slice`: зрізи таблиць документа — найважчий регулярний запит
 * системи (`GET /documents/{id}/tables/{id}`, бюджет p95 1.5 с на 500×60).
 *
 * ⛔ Перший елемент тут — `'table-slice'`, а не `'documents'`, і це не
 * недогляд. Ключ у такому вигляді вже лежить у кеші (`DocumentGrid.tsx`
 * будує його рядковим літералом), і будь-яка «краща» форма розвела б
 * `useQuery` з `invalidateQueries` мовчки — рівно той дефект, заради якого ця
 * фабрика існує. Перевести сам `DocumentGrid` на фабрику — наступний крок
 * (`CL-04`/`D14-12` правлять той самий файл), тому до нього ключ тут
 * ПОВТОРЮЄ чинний, а не виправляє його.
 */
const slices = {
  /** Префікс усіх зрізів — для політики кешу і для «позначити застарілими». */
  all: () => ['table-slice'] as const,

  /**
   * Зріз одного екземпляра таблиці.
   *
   * ⚠ Період — у ключі, хоча `tableInstanceId` уже визначає його однозначно
   * (екземпляр існує на кожен період окремо, `R-A6`). Так само його тримає
   * `DocumentGrid`, і саме за ним адресується інвалідація по періоду.
   */
  one: (tableInstanceId: number, periodKey: number) =>
    ['table-slice', tableInstanceId, periodKey] as const,

  /** Paging (DESIGN-doc-server-paging §6): columns, maps, `totalRows`, `rowsetToken` - the only source of the length (R7). */
  frame: (tableInstanceId: number, periodKey: number) =>
    ['table-slice', tableInstanceId, periodKey, 'frame'] as const,

  /** Rows of page `n` of one view (`viewToken`: `rowsetToken` of the natural order or the query's view token). */
  page: (tableInstanceId: number, periodKey: number, viewToken: string, n: number) =>
    ['table-slice', tableInstanceId, periodKey, 'page', viewToken, n] as const,

  /** Per-view state that never goes through the page LRU (#1434 hatch set, ordered keys of a query). */
  view: (tableInstanceId: number, periodKey: number, queryHash: string) =>
    ['table-slice', tableInstanceId, periodKey, 'view', queryHash] as const,

  /** Counter of the manual cells of a long table (`manualCountOptions`). */
  manual: (tableInstanceId: number, periodKey: number) =>
    ['table-slice', tableInstanceId, periodKey, 'manual'] as const,

  /** Rows with a lost reference of a whole long table (`paging/lostRows.ts`). */
  lostRows: (tableInstanceId: number, periodKey: number) =>
    ['table-slice', tableInstanceId, periodKey, 'lost-rows'] as const,

  /**
   * Named rows of one table read by key for a dialog (frame + `POST …/rows/by-keys`, DESIGN §6 R2): under the table's prefix, so
   * the same invalidation that re-reads the grid re-reads them.
   */
  rowsByKey: (tableInstanceId: number, periodKey: number, rowKeys: readonly string[]) =>
    ['table-slice', tableInstanceId, periodKey, 'by-key', [...rowKeys].sort()] as const,
};

/** Which paging resource a slice key names; `null` - the prefix or another domain. */
export function slicePartOf(key: readonly unknown[]): 'frame' | 'page' | 'view' | 'totals' | null {
  if (!isSliceKey(key) || key.length < 4) return null;
  const part = key[3];

  return part === 'frame' || part === 'page' || part === 'view' || part === 'totals' ? part : null;
}

/** Чи належить ключ домену зрізів. */
export function isSliceKey(key: readonly unknown[]): boolean {
  return key.length >= 1 && key[0] === 'table-slice';
}

/** Адреса зрізу з ключа; `null` — ключ не того домену або неповний. */
export function sliceAddressOf(
  key: readonly unknown[],
): { tableInstanceId: number; periodKey: number } | null {
  if (!isSliceKey(key) || key.length < 3) return null;

  const [, tableInstanceId, periodKey] = key;
  if (typeof tableInstanceId !== 'number' || typeof periodKey !== 'number') return null;

  return { tableInstanceId, periodKey };
}

/**
 * Домен `editAssignments`: передачі місяця третій стороні (EA-5a…5d).
 *
 * ⛔ Чотири клієнтські лінії мали чотири різні ключі «моїх передач»
 * (`['edit-assignments','mine',id]`, `['edit-assignments','mine']`,
 * `['editAssignments','mine']`): інвалідація однієї мовчки не зачіпала
 * решту. Усе — лише звідси; перший елемент завжди `'editAssignments'`, тож
 * `all()` скидає домен цілком, а `mine()` без аргументу — префікс усіх
 * `mine(docId)`.
 */
const editAssignments = {
  /** Префікс усього домену. */
  all: () => ['editAssignments'] as const,

  /**
   * «Мої» передачі (виконавець / «чекає моєї валідації»). Без `documentId` -
   * усі документи («Мої задачі», `GET /me/edit-assignments`); з ним - зріз
   * одного документа (смуга виконавця). `mine()` є префіксом `mine(id)`.
   */
  mine: (documentId?: number) =>
    documentId === undefined
      ? (['editAssignments', 'mine'] as const)
      : (['editAssignments', 'mine', documentId] as const),

  /** Передачі ОДНОГО документа (шторка власника, `GET /documents/{id}/edit-assignments`). */
  forDocument: (documentId: number) => ['editAssignments', 'document', documentId] as const,

  /** Збережені набори виконавців власника. */
  editorSets: () => ['editAssignments', 'sets'] as const,

  /** Кандидати-виконавці документа за пошуковим рядком. */
  candidates: (documentId: number, query: string) =>
    ['editAssignments', 'candidates', documentId, query] as const,
};

/**
 * Домен `document` - лише ті ключі, що потрібні новому коду. Форма ТА САМА,
 * що в літералах `DocumentPage` (`['document', id, period]`): префіксна
 * інвалідація `SheetActions`/імпорту/передач зіставляється за першими
 * елементами, тому змінювати форму не можна.
 */
const documentKeys = {
  /** Префікс усіх запитів документа (`['document', id]`) - усі періоди й похідні. */
  ofDocument: (documentId: number) => ['document', documentId] as const,

  /** Зведення документа за періодом - ключ `useQuery` у `DocumentPage`. */
  summary: (documentId: number, periodKey: number | undefined) =>
    ['document', documentId, periodKey] as const,

  /**
   * «Calculation results» за рік (`/documents/:id/results`). Під префіксом `['document', id]`: перерахунок і
   * робочий процес документа інвалідують і цей огляд. Третій елемент — рядок, тож із `summary` (число) не збігається.
   */
  calculationYear: (documentId: number, year: number) =>
    ['document', documentId, 'calculation-year', year] as const,

  /**
   * Зведення огляду року за фільтрами (`filters` — рядок параметрів запиту, `filterParams(...).toString()`): ті самі
   * фільтри — той самий ключ, інші — інший (лічильники інші). Під префіксом `calculationYear`.
   */
  calculationYearSummary: (documentId: number, year: number, filters: string) =>
    ['document', documentId, 'calculation-year', year, 'summary', filters] as const,

  /** Сторінка виходів таблиці огляду року: таблиця, фільтри й зсув — різні дані, різні ключі. */
  calculationYearRows: (documentId: number, year: number, table: string, filters: string, offset: number) =>
    ['document', documentId, 'calculation-year', year, 'rows', table, filters, offset] as const,
};

/**
 * Домен `projects`: перелік УСІХ видимих проєктів (AN-91 / L8-10).
 *
 * ⛔ Ключ `['projects']` читали шість екранів із власним `queryFn`; один із них
 * просив `?limit=200` і клав у ТОЙ САМИЙ запис кешу обрізаний перелік — блокування
 * архіву не спрацьовувало для проєкту поза першою сторінкою. Тепер ключ — лише
 * звідси, а `queryFn` — лише `fetchAllProjects` (`features/projects/allProjects.ts`,
 * `projectsQuery`); сторож `projectsQueryKey.guard.test.ts` не пускає літерал
 * `['projects']` поза цим файлом.
 */
const projects = {
  /** `GET /api/v1/projects` — усі сторінки (`fetchAllProjects`); префікс запитів `['projects', …]`. */
  all: () => ['projects'] as const,
};

/**
 * Domain `tableChat` (TC, table discussion). The message window itself is NOT a query (it is a polled window with
 * older pages; see `features/tableChat/useChatWindow.ts`); queries are the per-document summary, the mention
 * candidates and the "mentions" block of My tasks.
 */
const tableChat = {
  /** Prefix of the whole domain. */
  all: () => ['tableChat'] as const,

  /** `GET /documents/{id}/discussions/summary` — counters of every table the user sees. */
  summary: (documentId: number) => ['tableChat', 'summary', documentId] as const,

  /** `GET /me/table-discussion-mentions` — unread mentions for My tasks. */
  mentions: () => ['tableChat', 'mentions'] as const,

  /** `GET /documents/{id}/tables/{code}/mention-candidates?q=` — people who can see the table. */
  candidates: (documentId: number, tableCode: string, periodKey: number, query: string) =>
    ['tableChat', 'candidates', documentId, tableCode, periodKey, query] as const,
};

/**
 * Домен `units`: каталог одиниць виміру (`GET /api/v1/units`, D13).
 *
 * ⛔ Форма `['units']` — префікс, за яким `UnitsPage`/`UnitEditModal` інвалідовують каталог
 * і подробиці після збереження/видалення одиниці. Літерал `['units'…]` поза цим файлом
 * заборонено сторожем `unitsQueryKey.guard.test.ts`: розійшлися б кеш і інвалідація.
 */
const units = {
  /** `GET /api/v1/units` — увесь каталог; префікс `['units', id, …]` подробиць одиниці. */
  all: () => ['units'] as const,

  /** `GET /api/v1/units/{id}` — подробиці одиниці (редактор і панель на `/admin/units`). */
  detail: (unitId: number) => ['units', unitId, 'detail'] as const,

  /** `GET /api/v1/units/{id}/usage` — де вживається одиниця; `undefined` — поки діалог видалення закритий. */
  usage: (unitId: number | undefined) => ['units', unitId, 'usage'] as const,
};

/**
 * Домен `gasComposition`: сторінка «Склад газу» (D-610). `['gasComposition']` — префікс; перелік, шторка потоку й
 * компоненти — під ним, тож одна інвалідація префікса оновлює все після імпорту з FLERT.
 */
const gasComposition = {
  all: () => ['gasComposition'] as const,
  /** `GET /api/v1/gas-composition/streams` — перелік потоків і стан імпорту. */
  streams: () => ['gasComposition', 'streams'] as const,
  /** `GET /api/v1/gas-composition/streams/{id}` — потік з кейсами й версіями. */
  stream: (id: number | undefined) => ['gasComposition', 'stream', id ?? null] as const,
  /** `GET /api/v1/gas-composition/components` — компоненти для редактора. */
  components: () => ['gasComposition', 'components'] as const,
};

/**
 * Домен `calcSubjects` (✎ integ-flert-ui): розрахунки без документа (факели). `['calcSubjects']` — префікс; періоди й
 * результати суб'єкта — під `subject(id)`, тож одна інвалідація після прогону чи погодження оновлює шторку цілком.
 */
const calcSubjects = {
  all: () => ['calcSubjects'] as const,
  /** `GET /api/v1/calc-subjects` — перелік і права. */
  list: () => ['calcSubjects', 'list'] as const,
  /** Префікс усього, що стосується одного суб'єкта. */
  subject: (id: number) => ['calcSubjects', 'subject', id] as const,
  /** `GET /api/v1/calc-subjects/{id}/periods`. */
  periods: (id: number) => ['calcSubjects', 'subject', id, 'periods'] as const,
  /** `GET /api/v1/calc-subjects/{id}/periods/{periodKey}/results`. */
  results: (id: number, periodKey: number | null) => ['calcSubjects', 'subject', id, 'results', periodKey] as const,
  /** ✎ sync-months-outside-project: rejected rows of the last run of the month. */
  rejections: (id: number, periodKey: number | null) => ['calcSubjects', 'subject', id, 'rejections', periodKey] as const,
};

/**
 * Єдина точка правди для ключів TanStack Query.
 *
 * Охоплює домени, потрібні для першого зрізу навігаційної архітектури —
 * breadcrumbs (`PR #3`) і prefetch за наміром (`PR #5`) резолвитимуть назви й
 * підвантажуватимуть дані саме цими ключами, а не власними рядковими
 * літералами. Інші домени (`documents`, `periods`, `units`…)
 * лишаються на попередньому взірці — цей зріз навмисно обмежений маршрутами,
 * що отримають breadcrumbs першими (шаблони/версії, довідники, методології).
 */
/**
 * Домен `reportDatasets`: звітні набори (`/api/v1/report-datasets`, RDS). `['reportDatasets']` — префікс: перелік і
 * все про окремий набір — під ним, тож збереження чернетки чи публікація інвалідовують одним префіксом.
 */
const reportDatasets = {
  /** `GET /api/v1/report-datasets` — перелік наборів. */
  all: () => ['reportDatasets'] as const,

  /** `GET /api/v1/report-datasets/{id}/draft` — опис для редактора. */
  editor: (datasetId: number) => ['reportDatasets', datasetId, 'editor'] as const,

  /** `GET /api/v1/report-datasets/{id}/revisions` — історія редакцій. */
  revisions: (datasetId: number) => ['reportDatasets', datasetId, 'revisions'] as const,

  /** `GET /api/v1/report-datasets/coverage?datasetId=` — покриття діючої редакції чинними версіями шаблонів. */
  coverage: (datasetId: number) => ['reportDatasets', datasetId, 'coverage'] as const,

  /** Підсумок останньої нічної перевірки «рядки поза межею» набору. */
  rangeCheck: (datasetId: number) => ['reportDatasets', datasetId, 'rangeCheck'] as const,

  /** `GET /api/v1/report-datasets/template-version-impact/{id}` — що публікація версії шаблону зробить із наборами. */
  templateVersionImpact: (templateVersionId: number) => ['reportDatasets', 'templateVersionImpact', templateVersionId] as const,

  /** `GET /api/v1/report-datasets/join-columns` — колонки вʼюхи приєднання (метадані; `kind` `null` — шапка документа). */
  joinColumns: (kind: string | null, code: string, table: string | null) =>
    ['reportDatasets', 'joinColumns', kind, code, table] as const,

  /** `GET /api/v1/report-datasets/source-columns` — колонки вʼюхи таблиці шаблону (метадані, від набору не залежать). */
  sourceColumns: (templateCode: string, sheetCode: string, tableCode: string, shape: string) =>
    ['reportDatasets', 'sourceColumns', templateCode, sheetCode, tableCode, shape] as const,

  /** `GET /api/v1/report-datasets/calc-subjects` — потоки розрахунку для джерела «Зовнішній розрахунок» (integ-calc-pi-3). */
  calcSubjects: () => ['reportDatasets', 'calcSubjects'] as const,
};

/** People who work in place of an owner. `['standIns']` is the prefix of all of it: one change of an entry clears everything. */
const standIns = {
  all: () => ['standIns'] as const,

  /** `GET /api/v1/me/stand-ins`. */
  mine: () => ['standIns', 'mine'] as const,

  /** `GET /api/v1/projects/{id}/stand-ins`. */
  project: (projectId: number) => ['standIns', 'project', projectId] as const,

  /** People to choose from, by a part of the name. */
  people: (projectId: number, ownerUserId: number, text: string) => ['standIns', 'people', projectId, ownerUserId, text] as const,

  /** Documents of the owner to choose from, by a part of the name. */
  documents: (projectId: number, ownerUserId: number, text: string) => ['standIns', 'documents', projectId, ownerUserId, text] as const,
};

export const queryKeys = {
  standIns,
  templates,
  registries,
  methodologies,
  slices,
  editAssignments,
  document: documentKeys,
  projects,
  tableChat,
  units,
  reportDatasets,
  gasComposition,
  calcSubjects,
};
