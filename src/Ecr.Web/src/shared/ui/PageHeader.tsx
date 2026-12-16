import { lazy, Suspense, useContext, useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Anchor, Group, Stack, Text, Title } from '@mantine/core';
import { Link } from 'react-router-dom';
import { PageDescriptionContext } from './pageDescription';
import { announceRoute } from './RouteAnnouncer';
import { t } from '@/shared/i18n';
import { RouteHeadingClass } from '@/shared/theme/routeHeading';
import { interactedSinceRouteStart } from '@/shared/a11y/routeInteraction';

/**
 * ⛔ Кластер дій — ЗА `import()`, і це вимога бюджету (`D-132`), а не смак.
 *
 * `PageHeader` стоїть на кожній сторінці, тож усе статичне в ньому лягає в усі
 * 24 маршрутні чанки. Виміряно на `TemplateVersionPage` (межа 250.0 КБ gzip):
 * розширення шапки коштувало +0.6 КБ КОЖНОМУ маршруту, і два маршрути, що
 * стояли за пів кілобайта від межі, перевалили за неї. Кнопки, меню й
 * `actionButton` — найбільша частина цього приросту; підстави, чому лівий
 * блок лишається тут, а не їде слідом, описані в `PageHeaderActions.tsx`.
 *
 * ⚠ `fallback={actions}`, а не `null`: 24 чинні сторінки передають дії саме
 * пропом `actions`, і вони мусять бути на екрані з першого кадру. Нові кнопки
 * з'являються на кадр пізніше — і платять за це лише ті сторінки, які їх
 * замовили.
 */
const PageHeaderActions = lazy(() => import('./PageHeaderActions'));

/**
 * Чи остання взаємодія людини була з клавіатури (`X-37`).
 *
 * ⛔ Заголовок отримує фокус ПРОГРАМНО (нижче), і Chromium малює йому
 * `:focus-visible` щоразу, коли до цього клавіатурного фокуса не було взагалі
 * — тобто після відкриття адреси, оновлення сторінки, переходу з закладки.
 * На живому стенді рамка стояла навколо назви кожного екрана після переходу
 * МИШЕЮ, і читалася як виділений, «активний» елемент, яким вона не є.
 *
 * ⚠ Тому видимість фокуса тепер вирішує НАШ облік модальності, а не
 * евристика браузера: `focus({ focusVisible })` (FocusOptions). Прийшла
 * людина клавіатурою — кільце лишається (тихе, `motion.css`), і вона бачить,
 * звідки продовжиться `Tab`; мишею чи з адреси — фокус переїжджає так само
 * (читалка оголошує екран), але без рамки.
 *
 * ⚠ Модульний стан, а не React: це властивість сеансу вкладки, а не
 * компонента; слухачі стоять у фазі перехоплення, щоб побачити подію раніше
 * за будь-який `stopPropagation`.
 */
let keyboardModality = false;

if (typeof document !== 'undefined') {
  document.addEventListener(
    'keydown',
    (event) => {
      if (!event.metaKey && !event.ctrlKey && !event.altKey) keyboardModality = true;
    },
    true,
  );
  document.addEventListener(
    'pointerdown',
    () => {
      keyboardModality = false;
    },
    true,
  );
}

/**
 * Дія в шапці сторінки (`KIT.md` §6.4: `{label, icon, onClick|href, id}`).
 *
 * ⛔ Саме ОПИС дії, а не готовий вузол. Готовий `ReactNode` не можна перекласти
 * в пункт меню: правило «понад 2 `secondary` — у меню» (директива №15, §2,
 * Шар 2) вимагає знати ПІДПИС і ДІЮ окремо, а з довільного вузла їх не
 * дістати. Наявний проп `actions` (вузол) лишається і нічого не втрачає — він
 * просто не бере участі в переливанні в меню.
 */
export interface HeaderAction {
  /** Підпис кнопки або пункту меню. Приходить пропом, а не з каталогу: шапка
   *  не знає, який саме рядок потрібен цьому екрану. */
  readonly label: string;

  /** Дія. Або вона, або `href` — не обидва. */
  readonly onClick?: (() => void) | undefined;

  /** Перехід замість дії; маршрут застосунку, не зовнішня адреса. */
  readonly href?: string | undefined;

  /** Недоступна дія лишається ВИДИМОЮ і поясненою — її ховає викликач,
   *  коли права немає взагалі. */
  readonly disabled?: boolean | undefined;
}

export interface PageHeaderProps {
  /** Назва екрана: вона ж отримує фокус, вона ж оголошується. */
  readonly title: string;

  /** Довільні дії праворуч — чинний проп, поведінка не змінилася. */
  readonly actions?: ReactNode;

  /** Значок стану поруч із назвою (`StatusBadge` тощо). */
  readonly badge?: ReactNode;

  /** Скільки об'єктів на екрані. */
  readonly count?: number | undefined;

  /** Рядок пояснення під назвою — людською мовою, не кодом. */
  readonly meta?: ReactNode;

  /**
   * Що це за екран і що тут робити — одним-двома реченнями під назвою (UI-11,
   * `KIT.md` §6.4 `subtitle`). Без пропа береться пояснення маршруту
   * (`handle.descriptionKey`, `PageDescriptionContext`); `null` — без
   * пояснення навіть там, де маршрут його має.
   */
  readonly description?: string | null | undefined;

  /** «← Back to …» для вкладеної сторінки. `label` — ВЕСЬ напис: слова
   *  «Back to» у каталозі немає, і вигадувати ключ тут не можна. */
  readonly back?: { readonly label: string; readonly href: string } | undefined;

  /** Головна дія екрана. Рівно одна (`L1`), і саме вона — `filled`. */
  readonly primary?: HeaderAction | undefined;

  /** Другорядні дії. Понад дві — усі йдуть у меню (`PageHeaderActions.tsx`). */
  readonly secondary?: readonly HeaderAction[] | undefined;

  /** Дії, яким місце лише в меню. */
  readonly more?: readonly HeaderAction[] | undefined;

  /** Підпис кнопки меню. Літерал за замовчуванням із тієї ж причини, що й
   *  `notificationCloseButtonProps` у `notify.ts`: ключа в каталозі
   *  (`09-seed.sql`) ще немає, а `t()` на неіснуючий ключ показав би читалці
   *  `⟦…⟧` замість імені кнопки. */
  readonly moreLabel?: string | undefined;

  /** ✎ C-14: тримати під пояснення висоту двох рядків — для сторінок, де під шапкою вкладки з різними поясненнями. */
  readonly reserveDescriptionLines?: boolean | undefined;

  /**
   * ✎ doc-head-a2 (макет A″, стан 33): довга назва — один рядок із трикрапкою, повна — у `title` (сторінка документа: справа
   * в тому ж рядку смуга місяців). Без пропа — як було (назва переноситься).
   */
  readonly clampTitle?: boolean | undefined;
}

/**
 * Заголовок сторінки з місцем для дій праворуч.
 *
 * ⛔ Заголовок ще й **приймає фокус** при відкритті екрана (`ФВ-14.19`).
 * Користувач клавіатури після переходу опиняється «ніде»: фокус лишається на
 * пункті меню попереднього екрана, і `Tab` веде його по навігації заново —
 * тобто кожен перехід коштує йому десятка натискань.
 *
 * ⛔ Розширення (директива №15, §2, Шар 2) НЕ торкається ні фокуса, ні
 * оголошення: обидва ефекти лишилися дослівно тими самими, а весь новий вміст
 * малюється навколо того самого `<Title order={1} size="h3" ref tabIndex={-1}>`. Тест
 * `pages/__tests__/ChangePasswordPage.pageHeader.test.tsx` (фокус, `tabindex`,
 * `aria-live`, РІВНО один заголовок) лишився без жодної правки — це й було
 * критерієм приймання.
 *
 * ⛔ `D15-06`: елемент без даних не малюється. Жодної обгортки «про запас» —
 * без `badge`/`count`/`meta`/`description`/`back`/дій розмітка дослівно та сама, що була до
 * розширення. Порожній `<div>` коштує не нічого: він з'їдає відступ і збиває
 * `justify="space-between"`.
 */
/**
 * Перша шапка після завантаження сторінки ще не бачила жодної навігації. Далі це `false`.
 */
let coldLoad = true;

/**
 * Чи людина вже сама поставила фокус, поки шапка (ліниві чанки, дані) доїжджала.
 *
 * ⛔ Шапка забирала фокус БЕЗУМОВНО в мить монтування. Але монтується вона не одразу:
 * чанк маршруту й дані приходять пізніше за перший кадр, і за цей час людина вже
 * могла поставити курсор у комірку сітки (тоді `focusin` ПОЗА сіткою роззброює
 * вставку з буфера, `bodyPaste`, — e2e `gridPasteAfterEditor`) або натиснути Enter
 * на кнопці згортання меню (фокус падав на `h1`, WCAG 2.4.3, e2e `navbarCollapse`).
 *
 * Фокус «не людини» — це `body` / `main` / вузол, якого вже немає. Усе інше — вибір
 * людини, його не відбираємо:
 *   — у змісті сторінки (`main`) — завжди: перехід між екранами знімає старий зміст
 *     до ефекту шапки, тож там фокус уже `body`;
 *   — поза ним (меню) — лише на ПЕРШОМУ монтуванні після завантаження: далі
 *     фокус на посиланні меню — це і є перехід, заради якого шапка бере фокус.
 */
function userAlreadyMovedFocus(heading: HTMLElement | null): boolean {
  const firstMount = coldLoad;
  coldLoad = false;

  // ⛔ Фокус міг лише ТИМЧАСОВО впасти на `body`: Escape в редакторі комірки прибирає поле разом
  // із фокусом, і шапка, що змонтувалась у цю щілину, відняла б його в сітки (e2e
  // `gridPasteAfterEditor`, escape). Людина вже діяла на екрані — шапка не втручається.
  if (interactedSinceRouteStart()) return true;

  const active = document.activeElement;
  if (active === null || active === document.body || active === document.documentElement) return false;
  if (!active.isConnected || active === heading) return false;
  if (active.tagName === 'MAIN') return false;

  if (heading?.closest('main')?.contains(active) === true) return true;

  return firstMount;
}

export function PageHeader({
  title,
  actions,
  badge,
  count,
  meta,
  description,
  back,
  primary,
  secondary,
  more,
  moreLabel = 'More',
  reserveDescriptionLines = false,
  clampTitle = false,
}: PageHeaderProps): JSX.Element {
  const heading = useRef<HTMLHeadingElement>(null);
  const focused = useRef(false);
  const routeDescriptionKey = useContext(PageDescriptionContext);
  const explanation =
    description !== undefined
      ? description
      : routeDescriptionKey !== undefined
        ? t(routeDescriptionKey)
        : null;

  // ⚠ `X-37`: живцем Chromium ігнорує `focusVisible: false` і все одно малює
  // `:focus-visible` після програмного фокуса. Тому, коли фокус переніс САМ
  // застосунок не після клавіатури, рамку знімає ще й власний стиль — до першого
  // `blur`: людина, що далі йде табом, отримує звичайне кільце на наступному
  // елементі, а сам заголовок — не кнопка й не поле.
  const [quietFocus, setQuietFocus] = useState(false);

  useEffect(() => {
    // ⛔ Рівно ОДИН раз за монтування. Заголовок сторінки документа
    // уточнюється після завантаження даних, і фокус за кожною зміною назви
    // висмикував би курсор із поля, у якому користувач уже пише.
    if (focused.current) return;

    focused.current = true;
    if (userAlreadyMovedFocus(heading.current)) return;
    // ⚠ `focusVisible` — див. `keyboardModality` вище (`X-37`).
    if (!keyboardModality) setQuietFocus(true);
    // ✎ 27.11 (periodNavBounds): `preventScroll` — фокус для зчитувача, але без прокрутки: заголовок документа монтується
    // знову після перемикання періоду (скелет → документ), і фокус тягнув сторінку вгору поверх збереженої позиції.
    heading.current?.focus({ focusVisible: keyboardModality, preventScroll: true } as FocusOptions);
  }, []);

  useEffect(() => {
    announceRoute(title);
  }, [title]);

  const headingNode = (
    /*
     * ⚠ `tabIndex={-1}`: заголовок приймає фокус програмно, але НЕ стає
     * зупинкою при обході табом. Інакше кожен екран додавав би користувачеві
     * зайве натискання на шляху до першого поля.
     */
    <Title
      // a11y (axe `page-has-heading-one`): заголовок екрана — єдиний `h1`;
      // розділи під ним — `h2`. Вигляд — `size="h3"`, як і досі.
      order={1}
      size="h3"
      ref={heading}
      tabIndex={-1}
      className={RouteHeadingClass}
      style={quietFocus ? { outline: 'none' } : undefined}
      data-quiet-focus={quietFocus ? '' : undefined}
      onBlur={() => setQuietFocus(false)}
      {...(clampTitle ? { lineClamp: 1, title } : {})}
    >
      {title}
    </Title>
  );

  const titleRow =
    shown(badge) || count !== undefined ? (
      <Group gap="xs" wrap="nowrap">
        {headingNode}
        {badge}
        {count !== undefined && (
          <Text size="sm" c="dimmed">
            {String(count)}
          </Text>
        )}
      </Group>
    ) : (
      headingNode
    );

  const left =
    back === undefined && !shown(meta) && !shown(explanation) ? (
      titleRow
    ) : (
      <Stack gap="xs">
        {back !== undefined && (
          <Anchor component={Link} to={back.href} size="sm">
            {`← ${back.label}`}
          </Anchor>
        )}
        {titleRow}
        {/* ⚠ Пояснення — ПІСЛЯ заголовка в розмітці: фокус і оголошення маршруту
            (`ФВ-14.19`) лишаються на заголовку, читалка доходить до пояснення
            наступним рядком. Дві строки й ~70 знаків — макет (`.page-sub`). */}
        {shown(explanation) && (
          <Text
            size="sm"
            c="dimmed"
            maw="70ch"
            lineClamp={2}
            // ✎ C-14 (P-1206-FULL-UI-PASS): під шапкою — вкладки з різними поясненнями (Security: роль / гранти /
            // люди), і один рядок замість двох піднімав смугу вкладок на ~19 px. Місце під обидва рядки — лише там
            // (`reserveDescriptionLines`), а не на кожній сторінці: інакше однорядкове пояснення лишало ~20 px порожнечі.
            mih={reserveDescriptionLines ? `calc(2 * var(--mantine-line-height-sm) * var(--mantine-font-size-sm))` : undefined}
            // ✎ DOCUX (огляд UI 27.11, Permit types): обрізане двома рядками пояснення — повністю в підказці.
            {...(typeof explanation === 'string' ? { title: explanation } : {})}
            data-testid="page-description"
          >
            {explanation}
          </Text>
        )}
        {shown(meta) && (
          <Text size="sm" c="dimmed">
            {meta}
          </Text>
        )}
      </Stack>
    );

  /*
   * ⛔ Перевірка саме ТУТ, а не всередині лінивого модуля: якби `import()`
   * стояв беззастережно, його замовляли б усі 24 маршрути і винесення не дало
   * б нічого. Сторінка, що нових дій не просить, іде рівно тим шляхом, що й до
   * розширення.
   */
  const wantsActions =
    primary !== undefined || (secondary?.length ?? 0) > 0 || (more?.length ?? 0) > 0;

  const right = wantsActions ? (
    <Suspense fallback={actions}>
      <PageHeaderActions
        actions={actions}
        primary={primary}
        secondary={secondary}
        more={more}
        moreLabel={moreLabel}
      />
    </Suspense>
  ) : (
    actions
  );

  return (
    <Group justify="space-between" mb="md">
      {left}
      {right}
    </Group>
  );
}

/**
 * Чи є в цьому вузлі що малювати (`D15-06`).
 *
 * ⚠ Перевірка не зводиться до `!== undefined`: `null`, `false` і порожній
 * рядок — звичайні значення умовного рендера у викликача
 * (`badge={isDraft && <StatusBadge …/>}`), і кожне з них дало б порожню
 * обгортку з відступом навколо нічого.
 */
function shown(node: ReactNode): boolean {
  return node !== undefined && node !== null && node !== false && node !== '';
}
