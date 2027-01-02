import { apiFetchIfChanged, setRequestLanguageTag } from '@/api/client';
import { isBusyRefusal, withBusyRetry } from '@/api/busyRetry';
import type { UiStringCatalog } from '@/api/types';

/**
 * Локалізація (D-11, D-95, ФВ-14.9).
 *
 * ⛔ Словників у збірці НЕМАЄ. Рядки приходять із сервера
 * (`GET /api/v1/ui-strings/{lang}`), інакше обіцянка «додати мову = запис у
 * реєстр, не збірка клієнта» невиконувана: назви аркушів приходили б із БД,
 * а меню й кнопки лишалися б у бандлі.
 *
 * З тієї ж причини мова — `string`, а не union: `'en' | 'ru' | 'kz'` не
 * скомпілювався б із четвертою мовою, тобто робив би саме те, що заборонено.
 */
export type Language = string;

/** Область каталогу: до входу доступна лише публічна (D-114). */
export type Scope = 'public' | 'private';

/** Мова, якою показувати, коли в користувача не задано іншої. */
export const DefaultLanguage: Language = 'en';

/**
 * Форма каталогу — **згенерована**, а не описана тут.
 *
 * ⛔ Рукописний інтерфейс чекав поля `language`, а сервер віддає
 * `languageCode` (`A7-16`). Поле не читалося, тож нічого не ламалося — тип
 * просто описував неіснуючу відповідь, і будь-яка спроба ним скористатися
 * дала б `undefined` у місці, де компілятор обіцяв рядок.
 */
type Catalog = UiStringCatalog;

/**
 * Підписка на зміну каталогу.
 *
 * ⛔ Без неї завантажений каталог не потрапляє на екран. Каталог живе в
 * модулі, а не в стані React: `loadCatalog` наповнює `loaded`, і React про це
 * не дізнається ніколи — компонент лишається з тим, що встиг прочитати під час
 * першого рендера, тобто **із самими ключами**.
 *
 * Дефект був живий і видимий кожному: сторінка входу показувала `login.title`
 * і `login.submit`, доки користувач не натискав клавішу в полі — і саме тоді
 * `useState` давав перерендер, а написи «раптом» з'являлися. Знайдено не
 * тестом, а відкриттям сторінки в браузері: жоден компонентний тест цього не
 * ловить, бо всі вони підставляють рядки самі.
 */
const catalogListeners = new Set<() => void>();
let catalogVersion = 0;

/**
 * Внутрішній код мови → тег мови BCP-47 для атрибута `lang`.
 *
 * ⛔ Записані ЛИШЕ коди, де внутрішнє ім'я розходиться зі стандартом. Сьогодні
 * такий один: `kz` — це код КРАЇНИ Казахстан (ISO 3166), а не мови; казахська
 * мова в BCP-47 — `kk` (ISO 639-1). Різниця не теоретична: `lang="kz"` для
 * читалки означає невідому мову, і вона мовчки відкочується до мови системи —
 * тобто дає рівно ту англійську вимову казахського тексту, заради усунення
 * якої атрибут і оновлюється.
 *
 * ⚠ Мапа переліку мов НЕ задає: невідомий код проходить як є. Інакше цей
 * об'єкт став би тим самим `['en','ru','kz']` у бандлі, який заборонено
 * вимогою «додавання мови — запис у реєстр, не збірка клієнта» (вгорі файлу):
 * четверта мова з реєстру просто не отримала б атрибута взагалі. Тут — не
 * список дозволених мов, а список ВИНЯТКІВ, де історичне внутрішнє ім'я не є
 * дійсним тегом.
 *
 * ⚠ Одне місце на весь клієнт саме тому, що розбіжність внутрішнього коду й
 * тегу неочевидна: друга копія цієї відповідності розійшлася б із першою
 * непомітно — обидві виглядали б правдоподібно.
 */
const LanguageTagOverrides: Record<string, string> = { kz: 'kk' };

/** Тег BCP-47 для внутрішнього коду мови. */
function languageTag(lang: Language): string {
  return LanguageTagOverrides[lang] ?? lang;
}

/**
 * Зворотна відповідність: тег BCP-47 → внутрішній код мови.
 *
 * ⛔ Дефект, який це закриває, — ДЗЕРКАЛЬНИЙ до `languageTag`. Назовні (у
 * `<html lang>`) `kz` уже віддається як `kk`; усередину ж браузерна перевага
 * приходила БЕЗ перекладу. Браузер із казахською оголошує `kk-KZ`, і
 * `preferredLanguage()` брала перші дві літери — `kk`. Коду `kk` у реєстрі
 * `sys_ecr.Language` немає (там історично `kz`), тож `loadCatalog('kk', …)`
 * ішов по неіснуючий каталог, і користувач із казахським браузером, який ще
 * жодного разу не перемикав мову вручну, отримував англійську. Тобто вибір
 * «за перевагами браузера» мовчки не працював саме для тієї мови, заради якої
 * розбіжність кодів і виникла.
 *
 * ⚠ Будується З `LanguageTagOverrides`, а не пишеться другим літералом: дві
 * рукописні копії однієї відповідності розійшлися б непомітно — обидві
 * виглядали б правдоподібно (той самий аргумент, що в коментарі вище).
 *
 * ⚠ Як і `LanguageTagOverrides`, це НЕ перелік дозволених мов: невідомий тег
 * проходить як є, інакше четверта мова з реєстру вимагала б перезбирання
 * клієнта — рівно те, що заборонено вимогою «додавання мови — запис у реєстр,
 * не збірка клієнта».
 */
const LanguageCodeOverrides: Record<string, string> = Object.fromEntries(
  Object.entries(LanguageTagOverrides).map(([code, tag]) => [tag, code]),
);

/** Внутрішній код мови для тега BCP-47 (мови браузера). */
function languageCode(tag: string): Language {
  return LanguageCodeOverrides[tag] ?? tag;
}

/**
 * Приводить `<html lang>` до активної мови.
 *
 * ⚠ `index.html` стартує з `lang="en"` — це `DefaultLanguage`, щоб перший кадр до запуску скрипта не
 * суперечив першому оновленню. Пояснення живе тут, а не коментарем у розмітці: коментарі `index.html`
 * Vite переносить у збірку як є, і продакшн-сторінка показувала б внутрішні нотатки (A2-09).
 *
 * ⛔ Дефект, який це закриває: `index.html` оголошував мову документа
 * СТАТИЧНО (спершу навіть `uk` — українською інтерфейсу немає взагалі, це
 * робоча мова команди, а не мова продукту), і після цього її не чіпав ніхто.
 * Застосунок підтримує `en`/`ru`/`kz` і перемикає їх на ходу — а документ до
 * кінця сеансу лишався мовою розмітки збірки. Читалка бере правила вимови
 * саме з `lang`: російський чи казахський інтерфейс, озвучений англійською
 * фонетикою, не «трохи незручний», а непридатний для тих, хто інакше
 * працювати не може. Той самий атрибут керує переносами, лапками й
 * підстановкою шрифту.
 *
 * ⚠ Запис живе в шарі i18n, поруч із `current`, а НЕ ефектом у `AppLayout`.
 * Причин дві, і обидві — не про смак:
 *   1. `current` змінюється в п'яти місцях цього модуля (`setLanguage` і
 *      чотири шляхи `loadCatalog`), і жодне з них не є React-подією. Ефект в
 *      оболонці означав би, що джерело правди в одному файлі, а його наслідок
 *      — в іншому, який про частину цих шляхів не знає. До того ж текст
 *      показує не лише `AppLayout`: `LoginPage` і `KitchenSinkPage` живуть
 *      поза ним, і кожен потребував би власної копії ефекту.
 *   2. Атомарність (той самий клас, що `Q-305`): `bumpCatalog` кличе
 *      підписників (`useSyncExternalStore`) СИНХРОННО, без пакетування React.
 *      Запис ДО розсилки гарантує, що не існує кадру, у якому каталог нової
 *      мови вже показано, а документ ще оголошений старою. Ефект виконався б
 *      після рендера — тобто саме такий кадр і створював би.
 *
 * ⚠ Прямий запис у DOM повз React тут не виняток, а вже наявний у проєкті
 * прийом для атрибутів кореня документа — пор. `applyDensity()`
 * (`shared/theme/preferences.ts`), що так само пише `documentElement`.
 */
function applyDocumentLanguage(): void {
  // ⚠ Не кожне середовище виконання має DOM: цей модуль імпортують і
  // юніт-тести без jsdom.
  if (typeof document === 'undefined') return;

  const tag = languageTag(current);

  // ⚠ Порівняння, а не безумовний запис: `bumpCatalog` спрацьовує і тоді, коли
  // змінився сам ВМІСТ каталогу без зміни мови, а зміна атрибута кореня —
  // мутація, яку читалки й спостерігачі DOM бачать.
  if (document.documentElement.lang !== tag) document.documentElement.lang = tag;
}

/**
 * Оголошує транспорту мову, якою просити серверні тексти.
 *
 * ⛔ Без цього рядка вибір мови в застосунку на сервер НЕ ПОТРАПЛЯВ: мова
 * користувача живе лише в `localStorage`, у профілі її немає, а сервер бере мову
 * з `Accept-Language` (`CurrentUser.Language`; claim-а `ecr:lang` у токені немає),
 * який клієнт не виставляв. Тобто відмови приходили мовою СИСТЕМИ користувача,
 * а не тією, яку він обрав у шапці.
 *
 * ⚠ Напрямок один: i18n знає про транспорт, транспорт про i18n — ні.
 * Зворотний імпорт дав би цикл, бо каталог сам ходить через `apiFetch`.
 */
function applyRequestLanguage(): void {
  setRequestLanguageTag(languageTag(current));
}

/** Позначає, що вміст каталогу змінився. */
function bumpCatalog(): void {
  // ⛔ ДО розсилки підписникам, не після: див. пункт 2 у коментарі вище —
  // інакше перший рендер нової мови встигав би відбутися зі старим `lang`.
  applyDocumentLanguage();
  applyRequestLanguage();

  catalogVersion += 1;
  for (const listener of catalogListeners) listener();

  // ⚠ Каталог щойно змінився — відлік «він відстоявся» починається наново,
  // інакше скарга могла б надрукуватись рівно між двома сповіщеннями.
  scheduleMissingFlush();
}

/** Підписує слухача на зміни каталогу; повертає відписку. */
export function subscribeCatalog(listener: () => void): () => void {
  catalogListeners.add(listener);

  return () => {
    catalogListeners.delete(listener);
  };
}

/**
 * Версія каталогу.
 *
 * ⚠ Число, а не сам каталог: `useSyncExternalStore` порівнює знімок за
 * посиланням, і повернення об'єкта, що збирається наново, дало б нескінченний
 * цикл рендерів.
 */
export function catalogSnapshot(): number {
  return catalogVersion;
}

const loaded = new Map<string, Catalog>();
let current: Language = DefaultLanguage;

// ⚠ Початкова мова оголошується транспортові одразу, а не чекає на перший
// `bumpCatalog`. Інакше запити, зроблені ДО завантаження каталогу — а це,
// зокрема, сам вхід у систему, — ішли б без заголовка, і відмова на формі
// входу приходила б не тією мовою, що решта застосунку.
applyRequestLanguage();

/**
 * Ключі каталогу (`lang:scope`), у яких останнє завантаження закінчилося
 * відмовою (мережа, не-2xx) і збереженого запасного варіанта не було.
 *
 * ⛔ Окремо від `loaded`: «спробу завершено» (нижче, `isCatalogResolved`) і
 * «завантажилося без помилки» — РІЗНІ обіцянки. Без цього прапорця відмова
 * запиту й порожній-але-успішний каталог виглядають для виклику однаково —
 * і сторінка входу малювала б форму з голими ключами (`⟦login.title⟧`)
 * замість повідомлення про причину.
 */
const failed = new Set<string>();

/**
 * Чому каталог не завантажився (PSS-29): «сервер зайнятий» і «немає зв'язку» — різні поради людині.
 *
 * ⛔ Досі будь-яка відмова каталогу (зокрема `429` межі частоти на екрані входу) показувалася як «перевірте
 * мережеве з'єднання» — неправда, яка посилала людину лагодити справну мережу.
 */
export interface CatalogFailure {
  /** Сервер відповів «зайнято» (`429`, або `503` з `Retry-After`) і після повторів. */
  readonly busy: boolean;
  /** Через скільки секунд сервер радив повторити, якщо сказав. */
  readonly retryAfterSeconds: number | null;
}

/** Причина відмови за ключем `lang:scope` — поруч із `failed`. */
const failures = new Map<string, CatalogFailure>();

/** Ключі `lang:scope`, чий запит зараз чекає повтору після «зайнято». */
const retrying = new Set<string>();

/**
 * Ключ кешу в localStorage.
 *
 * ⚠ Ревізія — ЧИСЛО (`int` на сервері), і в ключі вона рядок лише тому, що
 * ключі localStorage — рядки. Читається вона звідти теж рядком, тому
 * порівнювати їх треба у вигляді рядка, а не числа.
 */
function storageKey(language: Language, scope: Scope, revision: string | number): string {
  return `uiStrings:${language}:${scope}:${revision}`;
}

/**
 * Ключ збереженого `ETag`.
 *
 * ⚠ Окремо від ключа з ревізією: `ETag` — це рядок сервера
 * (`"public-en-1"`), і збирати його на клієнті з ревізії означало б завести
 * друге джерело правди про формат, який сервер може змінити.
 */
function etagKey(language: Language, scope: Scope): string {
  return `uiStrings:${language}:${scope}:etag`;
}

/**
 * Чи розв'язано каталог для мови й області (`D-138`).
 *
 * ⛔ Оболонка не має права малювати текст, доки це не так. Інакше перший кадр
 * складається з позначених ключів — `⟦login.title⟧` замість назви системи, —
 * і користувач бачить його щоразу, поки йде запит. Стан завантаження чесніший
 * і коштує ті самі мілісекунди (`ФВ-14.21`).
 *
 * ⚠ «Розв'язано» означає САМЕ спробу, що завершилася: невдалий запит теж
 * лишає порожній каталог у `loaded` і теж розв'язує цю обіцянку — інакше
 * недоступний сервер вішав би сторінку входу назавжди.
 */
export function isCatalogResolved(lang: Language, scope: Scope): boolean {
  return loaded.has(`${lang}:${scope}`);
}

/**
 * Чи останнє завантаження каталогу для мови й області закінчилося відмовою
 * без запасного варіанта (`D-138`, `A7-33`-подібний дефект: сторінка входу
 * малювала форму з голими ключами, бо не розрізняла «завантажилося
 * порожнім через збій» і «завантажилося порожнім успішно»).
 *
 * ⚠ Незалежно від `isCatalogResolved` — та обіцянка лишається чинною і тут:
 * інакше недоступний сервер вішав би сторінку входу назавжди на спінері.
 * Ця функція відповідає на ІНШЕ питання: чи є в каталозі справжній вміст,
 * чи виклику треба показати повідомлення про збій замість форми.
 */
export function isCatalogFailed(lang: Language, scope: Scope): boolean {
  return failed.has(`${lang}:${scope}`);
}

/** Чому каталог мови й області не завантажився; `null` — не відмова (`isCatalogFailed` хибне). */
export function catalogFailure(lang: Language, scope: Scope): CatalogFailure | null {
  return failures.get(`${lang}:${scope}`) ?? null;
}

/**
 * Чи каталог зараз чекає автоматичного повтору, бо сервер відповів «зайнято» (PSS-29).
 *
 * ⚠ Для екрана входу: замість німого спінера — «сервер зайнятий, повторюємо…», щоб людина не тиснула F5
 * (кожне перезавантаження — ще кілька запитів у ту саму межу).
 */
export function isCatalogRetrying(lang: Language, scope: Scope): boolean {
  return retrying.has(`${lang}:${scope}`);
}

/** Мова, обрана зараз. */
export function language(): Language {
  return current;
}

/**
 * The language the last session of this browser was shown in. Apart from `uiLanguage`, which is a choice of a person: that one is carried over to
 * the settings of whoever signs in, and the language of somebody else's profile must not be.
 */
const LastSessionLanguageKey = 'uiLanguage:lastSession';

/**
 * Мова, яку слід показати до входу.
 *
 * ⚠ Порядок: мова останнього сеансу → збережений вибір → мова браузера → мова за замовчуванням.
 * Показати англійську тому, хто щойно перемкнувся на казахську, означає
 * змусити його перемикатися щоразу.
 */
export function preferredLanguage(): Language {
  const stored = safeGet(LastSessionLanguageKey) || safeGet('uiLanguage');
  if (stored) return stored;

  const browser = typeof navigator === 'undefined' ? '' : (navigator.language ?? '');
  if (browser.length < 2) return DefaultLanguage;

  // ⚠ `languageCode`, а не сам зріз: браузер надсилає ТЕГ BCP-47 (`kk-KZ`), а
  // решта модуля оперує внутрішніми кодами реєстру (`kz`). Без переведення
  // мова браузера потрапляла б у `loadCatalog` як код, якого в реєстрі немає.
  return languageCode(browser.slice(0, 2).toLowerCase());
}

/**
 * Мова, яку користувач колись обирав сам; `null` — вибору не було (`BE-20`).
 *
 * ⚠ На відміну від `preferredLanguage()`, без мови браузера: переносити на
 * сервер треба лише ВИБІР людини, а не здогад.
 */
export function storedLanguage(): Language | null {
  const stored = safeGet('uiLanguage');
  return stored !== null && stored.length > 0 ? stored : null;
}

/**
 * Ті, кому треба знати про ВИБІР мови (`BE-20`: синхронізація з сервером).
 *
 * ⚠ Реєстр, а не імпорт фічі: `shared` не знає, хто слухає.
 */
const chosenListeners = new Set<(value: Language) => void>();

/** Підписує на вибір мови; повертає відписку. */
export function onLanguageChosen(listener: (value: Language) => void): () => void {
  chosenListeners.add(listener);

  return () => {
    chosenListeners.delete(listener);
  };
}

/**
 * Мова, яку людина обрала саме на ЕКРАНІ ВХОДУ і з того часу не змінювала (A3).
 *
 * ⛔ Без цього вибір на логіні (форма російською) пропадав одразу після входу: оболонка вантажила
 * приватний каталог мовою профілю з БД (`me.language`), а `loadCatalog` ставить `current`, тож
 * інтерфейс повертався до `en`, хоч людина щойно обрала інше. Вибір свіжіший за збережений профіль
 * (як у `PreferenceSync.changed`), тому оболонка бере його як мову сесії й пише на сервер.
 *
 * ⚠ Будь-який наступний `setLanguage` (перемикач, значення сервера) знімає позначку: далі мову
 * визначає вже не логін. Сторінка входу знімає її й при монтуванні — вибір попереднього користувача
 * на спільному вікні не переходить до наступного.
 */
let loginChosen: Language | null = null;

/** Мова, обрана на екрані входу, або `null`. */
export function loginChosenLanguage(): Language | null {
  return loginChosen;
}

/** Сторінка входу: `value` — обрана людиною мова, `null` — позначку знято. */
export function markLoginChosenLanguage(value: Language | null): void {
  loginChosen = value;
}

/** Запам'ятовує вибір мови. */
export function setLanguage(value: Language): void {
  current = value;
  loginChosen = null;
  safeSet('uiLanguage', value);
  safeSet(LastSessionLanguageKey, value);
  bumpCatalog();

  for (const notify of [...chosenListeners]) notify(value);
}

/**
 * Лічильник поколінь запитів `loadCatalog` — за областю (`Q-255`).
 *
 * ⛔ Порівняння `current !== lang` наприкінці `loadCatalog` перевіряло лише
 * «це інша мова, ніж активна зараз», а не «це відповідь на ОСТАННІЙ виклик
 * для цієї області». Мережа не гарантує порядку відповідей: якщо користувач
 * двічі поспіль перемикає мову (клікнув не туди, одразу виправив), і
 * відповідь на ПЕРШИЙ (уже покинутий) виклик приходить ПІЗНІШЕ за відповідь
 * на ДРУГИЙ (останній вибір), активна мова мовчки відкочувалась до
 * покинутого вибору — без жодної подальшої дії користувача.
 *
 * ⚠ Лічильник, а не `AbortController`: `loadCatalog` викликається з кількох
 * незалежних місць (`LoginPage`, `AppLayout`, `LanguageSwitcher`), і кожне
 * тримало б власний контролер — тобто той самий стан довелося б дублювати.
 * Один монотонний номер на модуль і "останній виданий для області" в мапі —
 * рівно те, що потрібно, щоб відповісти на питання «це ще актуальний виклик?»
 * без зв'язку між викликами.
 */
let requestGeneration = 0;
const latestRequestForScope = new Map<Scope, number>();

/** Видає номер цього виклику `loadCatalog` і позначає його останнім для області. */
function beginRequest(scope: Scope): number {
  requestGeneration += 1;
  latestRequestForScope.set(scope, requestGeneration);
  return requestGeneration;
}

/** Чи досі це найостанніший виданий виклик `loadCatalog` для області. */
function isLatestRequest(scope: Scope, requestId: number): boolean {
  return latestRequestForScope.get(scope) === requestId;
}

/**
 * Завантажує каталог.
 *
 * ⚠ Кеш у `localStorage` за ключем із ревізією: сервер віддає `ETag`, ми
 * питаємо з `If-None-Match` і на `304` беремо збережене. Без цього кожне
 * відкриття сторінки тягнуло б кілька тисяч рядків заради того, щоб отримати
 * ті самі.
 */
export function loadCatalog(lang: Language, scope: Scope, unlessJustLoaded = false): Promise<void> {
  // Only a signed-in page asks for the private texts.
  if (scope === 'private') safeSet(LastSessionLanguageKey, lang);

  // The profile and the saved settings name the same language in the usual case, and both ask for its texts: one request answers both.
  const running = inFlight.get(scope);
  if (running?.lang === lang) return running.done;
  // The same when the first answer came before the second one asked. Not while another language is on its way: its answer would win.
  const age = Date.now() - (answeredAt.get(`${lang}:${scope}`) ?? -Infinity);
  if (unlessJustLoaded && running === undefined && current === lang && age >= 0 && age < JustLoadedMs) return Promise.resolve();

  const done = loadCatalogOnce(lang, scope).finally(() => {
    if (inFlight.get(scope)?.done === done) inFlight.delete(scope);
  });
  inFlight.set(scope, { lang, done });

  return done;
}

/** The last load of each scope while it is on its way; an older one has lost its turn anyway (`isLatestRequest`). */
const inFlight = new Map<Scope, { readonly lang: Language; readonly done: Promise<void> }>();

/** When the server last answered about the texts of a language and scope. */
const answeredAt = new Map<string, number>();
const JustLoadedMs = 10_000;

async function loadCatalogOnce(lang: Language, scope: Scope): Promise<void> {
  // ⚠ Лічильник живих завантажень — сигнал для `report()` нижче: доки він не
  // нуль, «ключа немає» означає лише «каталог ще їде», а не прогалину.
  // Зростає ДО першого `await`, спадає в `finally` — тобто на будь-якому
  // виході, включно з винятком.
  loadsInFlight += 1;

  try {
    await loadCatalogInto(lang, scope);
  } finally {
    loadsInFlight -= 1;
    scheduleMissingFlush();
  }
}

async function loadCatalogInto(lang: Language, scope: Scope): Promise<void> {
  const cacheKey = `${lang}:${scope}`;
  // ⚠ Номер береться ОДРАЗУ, до будь-якого `await`: якщо після цього виклику
  // стартує ще один `loadCatalog` для тієї ж області, він видасть собі більший
  // номер і стане "останнім" — а цей виклик, коли б не завершився, уже
  // побачить, що він застарів (`Q-255`).
  const requestId = beginRequest(scope);

  // ⚠ Збережене підставляється ЛИШЕ якщо в пам'яті ще нічого немає. Інакше
  // кожне повторне завантаження тієї самої мови перестворювало б об'єкт і
  // піднімало версію — тобто перемальовувало все дерево дарма ще ДО того, як
  // сервер відповість `304`.
  //
  // ⚠ Свіжіше значення, покладене в сховище іншою вкладкою, при цьому
  // пропускається — і це нормально: мережевий запит нижче однаково принесе
  // актуальне, а `ETag` не збігся б.
  const cached = readCached(lang, scope);
  if (cached !== null && !loaded.has(cacheKey)) {
    loaded.set(cacheKey, cached);

    // ⛔ Той самий клас дефекту, що в успішному шляху нижче (і що `Q-305`):
    // збережений каталог підставляється СИНХРОННО, до будь-якого `await`, і
    // якщо не оновити `current` тут-таки, підписник (`useSyncExternalStore`)
    // побачить «каталог для нової мови вже є» разом зі СТАРОЮ активною мовою
    // — саме цей шлях (кешоване значення з попереднього завантаження) і
    // спрацьовував на кожному відкритті застосунку, а не лише щойно
    // виправлений мережевий шлях.
    if (isLatestRequest(scope, requestId)) {
      current = lang;
    }
    bumpCatalog();
  }

  try {
    // ⚠ Умовний запит іде ЛИШЕ коли є що лишити при `304`. Без збереженого
    // каталогу відповідь «не змінилося» означала б порожній інтерфейс — тобто
    // рівно ту помилку, від якої кеш і рятує.
    // ⛔ PSS-29: «зайнято» (`429` з `Retry-After`) повторюється сам, з відступом, який назвав сервер, — а не
    // перетворюється одразу на «перевірте мережу». Повтор не потрібен, якщо цей виклик уже не останній.
    const fresh = await withBusyRetry(
      () =>
        apiFetchIfChanged<Catalog>(
          `/api/v1/ui-strings/${encodeURIComponent(lang)}?scope=${scope}`,
          cached === null ? null : safeGet(etagKey(lang, scope)),
        ),
      {
        shouldContinue: () => isLatestRequest(scope, requestId),
        onWait: () => {
          if (retrying.has(cacheKey)) return;
          retrying.add(cacheKey);
          bumpCatalog();
        },
      },
    ).finally(() => {
      retrying.delete(cacheKey);
    });

    // ⚠ Будь-яка відповідь сервера (навіть `304`) означає, що з'єднання є:
    // попередня відмова вже не описує поточний стан.
    failed.delete(cacheKey);
    failures.delete(cacheKey);
    answeredAt.set(cacheKey, Date.now());

    if (fresh === null) {
      // ⛔ `304`: сервер підтвердив, що збережене — чинне. Вміст НЕ
      // перестворюється, і версія НЕ зростає, якщо мова та сама: інакше
      // React перемалював би все дерево дарма, і виграш умовного запиту
      // зникав би рівно там, де він мав бути — на кожному відкритті
      // сторінки (`D-136`, директива №04 §3.3).
      //
      // ⚠ Ідентичність об'єкта в `loaded` зберігається саме тому, що ми його
      // не чіпаємо: `readCached` уже поклав його на початку, а тут немає
      // жодного `set`.
      //
      // ⚠ `isLatestRequest`: без цієї перевірки застаріла `304`-відповідь на
      // покинутий виклик могла б відкотити активну мову до вже покинутого
      // вибору, якщо вона приходить пізніше за відповідь на останній виклик
      // (`Q-255`).
      if (current !== lang && isLatestRequest(scope, requestId)) {
        current = lang;
        bumpCatalog();
      }

      return;
    }

    loaded.set(cacheKey, fresh.body);
    safeSet(storageKey(lang, scope, fresh.body.revision), JSON.stringify(fresh.body));
    safeSet(`uiStrings:${lang}:${scope}:revision`, String(fresh.body.revision));
    if (fresh.etag !== null) safeSet(etagKey(lang, scope), fresh.etag);

    // ⛔ `current` міняється в ТОМУ Ж сповіщенні, що й вміст `loaded`, а не в
    // окремому виклику `bumpCatalog()` нижче (той самий клас дефекту, що
    // Q-305: `bumpCatalog` викликає підписників — зокрема `useSyncExternalStore`
    // — СИНХРОННО, без пакетування React. Два окремих виклики означали б, що
    // React примусово перемальовує дерево між ними, і компонент бачить
    // «каталог для нової мови вже є» (`isCatalogResolved` — з `loaded`) РАЗОМ
    // із активною мовою, яка ще стара, — тобто саме той стан, на який `t()`
    // відповідає `⟦ключ⟧` і скаргою в консоль, хоча за мить усе стає на
    // місце. Живим доказом були розсипані «Немає рядка інтерфейсу: nav.*»
    // на КОЖНЕ відкриття застосунку — доки не встигав минути другий рендер.
    if (isLatestRequest(scope, requestId)) {
      current = lang;
    }
    bumpCatalog();
    return;
  } catch (error: unknown) {
    // ⚠ Недоступний каталог не робить застосунок непридатним: показуємо
    // збережений, а якщо його немає — позначаємо відмову (`isCatalogFailed`)
    // і лишаємо каталог розв'язаним порожнім, щоб `t()` не кидав виняток.
    //
    // ⛔ Раніше тут не було ані `failed.add`, ані `bumpCatalog()`: каталог
    // ставав «розв'язаним» мовчки, і виклик, що чекав саме ЦЬОГО перерендеру
    // (`useCatalog`/`useSyncExternalStore`), не отримував сигналу, доки щось
    // стороннє не змінювало версію. Для мови за замовчуванням (`current`
    // уже дорівнює `lang`) такого сигналу могло не бути взагалі — сторінка
    // входу лишалася на спінері назавжди замість показу помилки.
    if (cached === null) {
      failed.add(cacheKey);
      failures.set(
        cacheKey,
        isBusyRefusal(error)
          ? { busy: true, retryAfterSeconds: error.problem.retryAfterSeconds ?? null }
          : { busy: false, retryAfterSeconds: null },
      );
      loaded.set(cacheKey, { languageCode: lang, revision: 0, strings: {} });
      bumpCatalog();
    }
  }

  // ⚠ Версія зростає лише разом зі зміною мови: усі шляхи, що змінюють ВМІСТ,
  // уже покликали `bumpCatalog` самі. Зайвий виклик тут перетворив би кожне
  // завантаження каталогу на зайвий перерендер усього дерева.
  //
  // ⚠ `isLatestRequest`: без цієї перевірки відповідь на ПОКИНУТИЙ виклик
  // (користувач устиг перемкнути мову ще раз до того, як ця відповідь
  // прийшла) могла б мовчки відкотити активну мову назад — саме дефект
  // `Q-255`. Перевірка нічого не забороняє відповіді, що прийшла пізніше:
  // вона забороняє лише ЗАСТОСУВАННЯ зміни `current`, якщо цей виклик уже не
  // останній виданий для області.
  if (current !== lang && isLatestRequest(scope, requestId)) {
    current = lang;
    bumpCatalog();
  }
}

/**
 * Позначка відсутнього рядка (`D-138`).
 *
 * ⛔ Голий ключ показувати НЕ МОЖНА. `login.title` на екрані виглядає майже
 * правдоподібно — як технічна назва, як щось «так і задумано»; саме тому
 * `A7-33` прожила до живого запуску, хоч була видима кожному. Кутові дужки
 * роблять пропуск помітним з першого погляду і з будь-якої відстані.
 */
const Missing = { open: '⟦', close: '⟧' } as const;

/** Ключі, про які вже поскаржилися: щоб не залити консоль на кожному рендері. */
const reported = new Set<string>();

/**
 * Ключі, яких не знайшлося, але про які ще рано скаржитись (UI-прохід, F11).
 *
 * ⛔ Попередження було НЕПРАВДИВИМ на кожному холодному відкритті застосунку:
 * `useRouteTransitionFocus` рахує `document.title` з ланцюжка крихт — тобто
 * кличе `t('nav.*')` — у ПЕРШОМУ ж рендері `AppLayout`, ще ДО перевірки
 * `catalogReady` і задовго до того, як приватний каталог доїде. Усі 18 ключів
 * `nav.*` у каталозі є, підписи на екрані правильні — а в консолі лежала
 * скарга на кожен маршрут, який встиг відкритися першим. Шум такого роду не
 * нейтральний: він маскує справжні прогалини, заради яких ця скарга й існує.
 *
 * ⚠ Тому скарга не глушиться, а ВІДКЛАДАЄТЬСЯ. Рішення «є прогалина чи ні»
 * ухвалюється не в момент промаху, а коли каталог відстоявся, і тоді ключ
 * перевіряється ЩЕ РАЗ: знайшовся — мовчимо, не знайшовся — скаржимось тим
 * самим текстом, що й раніше.
 */
const pendingReports = new Set<string>();

/** Живі виклики `loadCatalog` — доки їх більше нуля, каталог «ще їде». */
let loadsInFlight = 0;

/**
 * Скільки чекати без змін каталогу, перш ніж вважати промах прогалиною.
 *
 * ⚠ Таймер потрібен саме для проміжку «рендер уже був — ефект, що замовляє
 * каталог, ще не виконався»: у ньому `loadsInFlight` законно нуль, і жоден
 * інший сигнал про майбутнє завантаження не існує. Далі ним керує вже
 * лічильник: `flushMissingReports` не друкує нічого, поки є живий запит.
 */
const CatalogSettleMs = 1_000;

let settleTimer: ReturnType<typeof setTimeout> | null = null;

/**
 * Повертає переклад за ключем із завантаженого каталогу.
 *
 * ⚠ Ланцюг запасних варіантів: мова → мова за замовчуванням → **позначений
 * ключ**. Порожнеча не показується ніколи: кнопка без напису виглядає як
 * зламаний інтерфейс.
 */
export function t(key: string, params?: Record<string, string | number>): string {
  const own = lookup(current, key);
  const template = own ?? lookup(DefaultLanguage, key);

  if (template === undefined) {
    report(key);

    // ⛔ Значення параметрів не губляться: `deny.Unknown` без своєї причини
    // перетворюється на те саме «недоступно», проти якого ця підказка й існує.
    const detail =
      params === undefined
        ? key
        : `${key} (${Object.entries(params)
            .map(([name, value]) => `${name}=${String(value)}`)
            .join(', ')})`;

    return `${Missing.open}${detail}${Missing.close}`;
  }

  if (params === undefined) return template;

  return withForms(template, params, own === undefined ? DefaultLanguage : current).replace(PlaceholderPattern, (match, name: string, end: string = '') => {
    if (!(name in params)) return match;
    const given = params[name];
    const value = Counts.test(name) && /^\d{4,}$/.test(String(given)) ? countText(Number(given)) : String(given);

    // A list cut short ("January, February, March…") closes the sentence itself: no second ending after it.
    return value.endsWith('…') ? value : value + end;
  });
}

const PlaceholderPattern = /\{(\w+)\}(\.(?!\.))?/g;

/**
 * F412: the word beside a number has its forms in the text itself: `Ends in {days} {days|day|days}`. Two forms are "one" and the rest, three are
 * "one", "few" and the rest (`ru`). A text whose number comes from outside the browser keeps one form: the server does not know this notation.
 *
 * ⚠ A number may come already written for the reader ("1,234", "1 234"); what is not a number takes the last form.
 */
export function withForms(template: string, params: Record<string, string | number>, lang: Language): string {
  if (!template.includes('|')) return template;

  return template.replace(/\{(\w+)\|([^{}|]*)\|(?:([^{}|]*)\|)?([^{}|]*)\}/g, (match, name: string, one: string, few: string | undefined, rest: string) => {
    if (!(name in params)) return match;
    const count = Number(String(params[name]).replace(/[\s,]/g, ''));
    const form = Number.isFinite(count) ? new Intl.PluralRules(languageTag(lang)).select(count) : 'other';

    return form === 'one' ? one : form === 'few' ? (few ?? rest) : rest;
  });
}

/**
 * Parameters that say how many: they are written as numbers of the language (`26 845`). A year, a version or an id
 * is not a quantity and keeps its digits as they are.
 */
const Counts = /^(count|total|rows|columns|cells|shown|documents)$|Count$/;

let countText: (value: number) => string = String;

/** `shared/format` hands in its number format: the texts know nothing of the formats, an import would be a cycle. */
export function setCountText(format: (value: number) => string): void {
  countText = format;
}

/**
 * Чи є рядок під цим ключем — мовою користувача або мовою за замовчуванням.
 *
 * ⛔ Навіщо поруч із `t()`: позначка `⟦ключ⟧` правильна там, де ключ
 * ЗОБОВ'ЯЗАНИЙ бути (кнопка, заголовок екрана) — прогалину в сіді має бути
 * видно. Але є другий випадок: підпис, похідний від ЗНАЧЕННЯ, яке видає
 * сервер, — код права, ім'я health-перевірки. Сервер завтра додасть нове
 * значення, ключа під нього в каталозі ще не буде, і `t()` намалював би
 * `⟦permission.Foo.Bar⟧` — тобто на місці цілком зрозумілого коду з'явилася б
 * геть незрозуміла позначка. Тоді виклик пише `hasText(key) ? t(key) : код`.
 *
 * ⚠ Обгортки `tOr(key, fallback)` тут НЕМАЄ навмисно: `t(key)` усередині неї
 * був би ОДНИМ динамічним місцем на всіх споживачів, і сторож
 * `EndpointCoverageTests.DynamicKeySites` не міг би сказати, який файл які
 * ключі породжує. Виклик `t(key)` стоїть у файлі-джерелі ключа — і там же
 * зареєстрований.
 *
 * ⚠ Перевірка не йде в `report()`: для похідного від даних ключа «його немає»
 * — очікуваний стан, і скарга в консоль була б тим шумом, який
 * `pendingReports` вище й прибирає.
 */
export function hasText(key: string): boolean {
  return (lookup(current, key) ?? lookup(DefaultLanguage, key)) !== undefined;
}

/**
 * Бере ключ на замітку — лише в режимі розробки і лише раз на ключ.
 *
 * ⚠ У збірці для розгортання мовчить: користувачеві консоль не показують, а
 * шум у ній заважає діагностувати справжні помилки.
 *
 * ⚠ Сама скарга — у `flushMissingReports`, і причина відкладення описана над
 * `pendingReports`.
 */
function report(key: string): void {
  if (!import.meta.env.DEV || reported.has(key) || pendingReports.has(key)) return;

  pendingReports.add(key);
  scheduleMissingFlush();
}

/** Перезапускає відлік «каталог відстоявся», якщо є про що скаржитись. */
function scheduleMissingFlush(): void {
  if (pendingReports.size === 0) return;

  if (settleTimer !== null) clearTimeout(settleTimer);
  settleTimer = setTimeout(flushMissingReports, CatalogSettleMs);
}

/**
 * Скаржиться на ті відкладені ключі, яких у каталозі так і немає.
 *
 * ⛔ Ключ перевіряється ЩЕ РАЗ, а не береться на віру з моменту промаху: саме
 * ця повторна перевірка й відрізняє «каталог ще не доїхав» від «каталог доїхав,
 * ключа немає». Без неї відкладення було б просто затримкою того самого
 * неправдивого попередження.
 */
function flushMissingReports(): void {
  settleTimer = null;

  // Запит іще живий — рішення передчасне; повернемось, коли він завершиться.
  if (loadsInFlight > 0) {
    scheduleMissingFlush();
    return;
  }

  for (const key of pendingReports) {
    if (reported.has(key)) continue;

    // Ключ з'явився разом із каталогом — скаржитись немає на що.
    if ((lookup(current, key) ?? lookup(DefaultLanguage, key)) !== undefined) continue;

    reported.add(key);
    console.error(`Missing UI string: ${key} (language ${current}).`);
  }

  pendingReports.clear();
}

/** Скидає перелік поскаржених ключів — для тестів. */
export function resetMissingReports(): void {
  reported.clear();
  pendingReports.clear();

  if (settleTimer !== null) {
    clearTimeout(settleTimer);
    settleTimer = null;
  }
}

function lookup(lang: Language, key: string): string | undefined {
  // ⛔ `?.` і на `strings` теж. Каталог — це ВІДПОВІДЬ СЕРВЕРА, а не наш
  // об'єкт: проксі, шлюз або застаріле збережене значення можуть віддати JSON
  // без цього поля. Без захисту `t()` кидає виняток на першому ж написі, а
  // виняток у рендері — це білий екран замість застосунку.
  return (
    loaded.get(`${lang}:private`)?.strings?.[key] ?? loaded.get(`${lang}:public`)?.strings?.[key]
  );
}

function readCached(lang: Language, scope: Scope): Catalog | null {
  const revision = safeGet(`uiStrings:${lang}:${scope}:revision`);
  if (revision === null) return null;

  const raw = safeGet(storageKey(lang, scope, revision));
  if (raw === null) return null;

  try {
    return JSON.parse(raw) as Catalog;
  } catch {
    return null;
  }
}

/**
 * Читання localStorage, яке не падає.
 *
 * У приватному вікні і при заблокованих даних сайту звернення кидає виняток —
 * і застосунок не піднімався б узагалі через кеш перекладів.
 */
function safeGet(key: string): string | null {
  try {
    return globalThis.localStorage?.getItem(key) ?? null;
  } catch {
    return null;
  }
}

function safeSet(key: string, value: string): void {
  try {
    globalThis.localStorage?.setItem(key, value);
  } catch {
    // Кеш — оптимізація; його відсутність не змінює поведінки.
  }
}
