import { EcrApiError, apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';

/**
 * Позиція каталогу джерела: елемент ієрархії AF або його атрибут (`ФВ-13.13`).
 *
 * ⚠ Псевдонім згенерованого типу, а не власне оголошення (`D-137`): поле, яке
 * сервер додасть завтра, має з'явитися тут само, а не розійтися мовчки.
 */
export type SourceCatalogItem = components['schemas']['SourceCatalogItem'];

/** Сторінка каталогу; `nextCursor === null` — сторінка остання. */
type SourceCatalogPage = components['schemas']['SourceCatalogPage'];

/**
 * Розмір сторінки, який просить клієнт.
 *
 * ⚠ Те саме число, що й серверний `DefaultLimit`, і просимо ми його ЯВНО.
 * Сервер підставить своє, якщо межі немає, — але тоді зміна його дефолту
 * мовчки змінила б і крок кнопки «показати ще», тобто те, що бачить людина.
 */
const CatalogPageLimit = 50;

/**
 * Один рівень каталогу.
 *
 * ⛔ Усі три поля ОБОВ'ЯЗКОВІ й приймають «порожньо» явним `null`. Під
 * `exactOptionalPropertyTypes` необов'язкове поле і поле зі значенням
 * `undefined` — різні речі, і саме на цій різниці загубився б `path`: виклик
 * без нього віддає КОРЕНІ, а не дочірні вузли, і помилка виглядала б як
 * «джерело не віддає дітей», а не як дефект клієнта.
 */
interface CatalogQuery {
  /** Шлях батьківського елемента; `null` — кореневий рівень. */
  readonly path: string | null;

  /** Рядок пошуку; порожній — без фільтра. */
  readonly search: string;

  /** Курсор із попередньої сторінки; `null` — перша сторінка. */
  readonly cursor: string | null;
}

/**
 * Читає сторінку каталогу імен джерела.
 *
 * ⛔ Адреса записана ПОВНІСТЮ одним літералом — той самий прийом, що в
 * `dataSourceApi.ts`: сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * шукає літерал `/api/v1/…`, і зібрана з частин адреса для нього не існує.
 */
export function fetchSourceCatalog(
  dataSourceId: number,
  query: CatalogQuery,
): Promise<SourceCatalogPage> {
  const params = new URLSearchParams({ limit: String(CatalogPageLimit) });

  if (query.path !== null && query.path.length > 0) params.set('path', query.path);
  if (query.search.length > 0) params.set('search', query.search);
  if (query.cursor !== null && query.cursor.length > 0) params.set('cursor', query.cursor);

  return apiFetch<SourceCatalogPage>(
    `/api/v1/data-sources/${dataSourceId}/catalog?${params.toString()}`,
  );
}

/** Право, без якого каталог не читається (те саме, що вимагає сервер). */
export const CatalogPermission = 'Integration.Manage';

/** «Джерело недоступне або не відповіло вчасно» — той самий код, що в `ErrorCodes.cs`. */
const SourceUnavailableCode = 'ECR-INT-0503';

/** «Джерело відмовило в автентифікації» — той самий код, що в `ErrorCodes.cs`. */
const SourceAuthRefusedCode = 'ECR-INT-0502';

/**
 * Чи це відмова, за яку відповідає ДЖЕРЕЛО, а не форма.
 *
 * ⛔ Різниця не косметична. `503`/`502` означають «чужа система зараз мовчить»:
 * виправити це в полі неможливо, і показ такої відмови під полем шляху сказав
 * би людині «ти ввела не те». Правильна відповідь — окремий стан із причиною і
 * кнопкою «повторити», а решта форми лишається робочою: шлях можна вписати
 * руками, і мапінг завести теж.
 *
 * ⚠ Гілка за КОДОМ, а не за статусом: `503` від проксі чи шлюзу не несе нашого
 * коду і є звичайним збоєм запиту (`ErrorAlert` із кореляцією).
 */
export function isSourceOutage(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;

  const code = error.problem.errorCode;

  return code === SourceUnavailableCode || code === SourceAuthRefusedCode;
}

/** Чи позиція каталогу — атрибут, тобто кінцевий вузол, який і мапиться. */
export function isAttribute(item: SourceCatalogItem): boolean {
  return item.kind === 'Attribute';
}

/**
 * PI-FLOW-A (`D-597`): види позицій каталогу. Плаский каталог дає лише `Element`/`Attribute`; ієрархічний
 * PI SQL Client — ще шаблони елементів, атрибути шаблону, вʼюхи й шаблони подій (Q1 людини 09.12).
 */
export type CatalogKind =
  | 'ElementTemplate'
  | 'TemplateAttribute'
  | 'TemplateView'
  | 'EventTemplate'
  | 'Element'
  | 'Attribute'
  /** Лише для збережених сутностей (`ext.SourceEntity.Kind`); каталог цих видів не віддає. */
  | 'EventTemplateAttribute'
  | 'Unclassified';

/** Позиція-маркер «показано перші N» (`kind = Truncated`, `code = ?truncated`, `displayName` = кількість показаних). */
export function isTruncatedMarker(item: SourceCatalogItem): boolean {
  return item.kind === 'Truncated';
}

const KnownKinds: readonly string[] = [
  'ElementTemplate',
  'TemplateAttribute',
  'TemplateView',
  'EventTemplate',
  'Element',
  'Attribute',
];

/** Вид позиції; невідомий рядок від сервера читається як елемент (так було до PI-FLOW-A). */
export function catalogKind(item: SourceCatalogItem): CatalogKind {
  return KnownKinds.includes(item.kind) ? (item.kind as CatalogKind) : 'Element';
}

/** Чи має позиція дочірній рівень («Open»): шаблон елементів або елемент зі шляхом. */
export function isNavigable(item: SourceCatalogItem): boolean {
  if (isTruncatedMarker(item)) return false;
  const kind = catalogKind(item);

  return (kind === 'ElementTemplate' || kind === 'Element') && item.path !== null && item.path.length > 0;
}

/**
 * Чи можна позицію завести сутністю збору зараз (PI-FLOW-A).
 *
 * ✎ ui2: шаблон елементів тепер теж можна завести (і «Open»). Атрибут шаблону — лише коли в з'єднанні вже є сутність
 * цього шаблону (`templateAttributeOwner`). ✎ PI-FLOW-C2: вʼюху теж можна завести — синк читає її рядки (AC-7).
 */
export function isChoosable(item: SourceCatalogItem): boolean {
  if (isTruncatedMarker(item)) return false;
  const kind = catalogKind(item);

  return (
    kind === 'Element' || kind === 'Attribute' || kind === 'EventTemplate' || kind === 'ElementTemplate' || kind === 'TemplateView'
  );
}

/**
 * Підпис виду (перекладений).
 *
 * ⚠ Кожен `t()` — з літералом: сторож `EndpointCoverageTests` має бачити ключі в тексті, а не в змінній.
 */
export function catalogKindLabel(kind: CatalogKind): string {
  switch (kind) {
    case 'ElementTemplate':
      return t('piflow.kindElementTemplate');
    case 'TemplateAttribute':
      return t('piflow.kindTemplateAttribute');
    case 'TemplateView':
      return t('piflow.kindTemplateView');
    case 'EventTemplate':
      return t('piflow.kindEventTemplate');
    case 'Element':
      return t('piflow.kindElement');
    case 'Attribute':
      return t('piflow.kindAttribute');
    case 'EventTemplateAttribute':
      return t('piflow.kindEventTemplateAttribute');
    case 'Unclassified':
      return t('piflow.kindUnclassified');
  }
}

/** Підказка «що означає вид» (перекладена). */
export function catalogKindHint(kind: CatalogKind): string {
  switch (kind) {
    case 'ElementTemplate':
      return t('piflow.kindElementTemplateHint');
    case 'TemplateAttribute':
      return t('piflow.kindTemplateAttributeHint');
    case 'TemplateView':
      return t('piflow.kindTemplateViewHint');
    case 'EventTemplate':
      return t('piflow.kindEventTemplateHint');
    case 'Element':
      return t('piflow.kindElementHint');
    case 'Attribute':
      return t('piflow.kindAttributeHint');
    case 'EventTemplateAttribute':
      return t('piflow.kindEventTemplateAttributeHint');
    case 'Unclassified':
      return t('piflow.kindUnclassifiedHint');
  }
}

/** Назва шаблону для атрибута шаблону: код `Шаблон|Атрибут` → `Шаблон`; `null` — коду без `|`. */
export function templateNameOf(item: SourceCatalogItem): string | null {
  const separator = item.code.indexOf('|');

  return separator > 0 ? item.code.slice(0, separator) : null;
}

/** Підпис позиції: опис із джерела, а якщо його немає — ім'я. */
export function catalogLabel(item: SourceCatalogItem): string {
  return item.displayName !== null && item.displayName.length > 0 ? item.displayName : item.code;
}

/**
 * Що саме підставляється в поле джерельного шляху мапінгу.
 *
 * ⚠ Припущення (названо в описі PR): у форму йде ПОВНИЙ шлях, а не саме ім'я.
 * `MappingPreview.unmappedSourceFields` порівнює `sourcePath`, тобто розриви
 * рахуються за шляхом; підставлене коротке ім'я збіглося б із полем джерела
 * лише випадково. Ім'я лишається запасним варіантом на випадок, коли джерело
 * шляху не назвало.
 */
export function catalogValueOf(item: SourceCatalogItem): string {
  return item.path !== null && item.path.length > 0 ? item.path : item.code;
}

const EntityKinds: ReadonlySet<string> = new Set<CatalogKind>([
  'ElementTemplate',
  'TemplateAttribute',
  'TemplateView',
  'EventTemplate',
  'Element',
  'Attribute',
  'EventTemplateAttribute',
  'Unclassified',
]);

/**
 * PI-FLOW-B (`D-600`): підпис збереженої сутності збору — «вид · власник › код» (власника немає — «вид · код»). Невідомий
 * вид читається як елемент (так було до `D-597`).
 */
export function sourceEntityLabel(kind: string | null | undefined, ownerCode: string | null | undefined, code: string): string {
  const label = catalogKindLabel(kind !== null && kind !== undefined && EntityKinds.has(kind) ? (kind as CatalogKind) : 'Element');

  return ownerCode !== null && ownerCode !== undefined && ownerCode.length > 0 ? `${label} · ${ownerCode} › ${code}` : `${label} · ${code}`;
}
