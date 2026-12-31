import {
  useCallback,
  lazy,
  Suspense,
  useEffect,
  useRef,
  useState,
  type CSSProperties,
  type JSX,
  type MouseEvent,
} from 'react';
import {
  Alert,
  AppShell,
  Badge,
  Burger,
  Button,
  Center,
  Group,
  Loader,
  ScrollArea,
  Skeleton,
  SimpleGrid,
  Stack,
  Text,
} from '@mantine/core';
import { useDisclosure, useMediaQuery } from '@mantine/hooks';
import { NavbarDesktopBreakpoint, NavbarDesktopQuery } from '@/app/navbarBreakpoint';
import { notifications } from '@mantine/notifications';
import { Navigate, Outlet, useLocation, useMatches } from 'react-router-dom';
import { AppScrollRestoration } from './AppScrollRestoration';
// ✎ 25.11: шматки КАРКАСА — через lazyWithReload: їхня відмова після оновлення перезавантажує сторінку, а не валить каркас.
import { lazyWithReload } from './chunkReload';
import { Breadcrumbs, isRouteHandle } from './Breadcrumbs';
import { NavbarCollapseToggle } from './NavbarCollapseToggle';
import { NavRouteLink } from './NavRouteLink';
import { NavGroupSection } from './NavGroupSection';
import { routes, type RouteHandle } from './routes';
import { visibleNavGroups } from './visibleNavGroups';

// ✎ b4b: 404 за макетом — лінивий чанк (рендериться всередині `<Suspense>` нижче),
// щоб не важчав спільний чанк оболонки кожного маршруту.
const NotFoundPage = lazy(async () => ({ default: (await import('./NotFoundPage')).NotFoundPage }));
import { routeTransitionClassName } from './motionTokens';
import { useRouteTransitionFocus } from './useRouteTransitionFocus';
import { usePreferenceSync } from '@/features/preferences/usePreferenceSync';
import { MaintenanceBanner } from '@/features/maintenance/MaintenanceBanner';
// ✎ debt-1109 x8: кнопка «My tasks» з лічильниками (черги завдань, передач, погоджень, повернень) — лінивим чанком,
// як і 404 та годинник бездіяльності: спільний чанк оболонки довів DocumentPage/DocumentsPage до межі 250 КБ (D-132).
// ⚠ «My tasks» і «Справка» — один лінивий компонент (`HeaderLaunchers.tsx`, бюджет `D-132`).
const HeaderLaunchers = lazyWithReload(async () => ({ default: (await import('./HeaderLaunchers')).HeaderLaunchers }));
// ✎ debt-1109 x8: кнопка палітри (Ctrl+K) — теж лінивим чанком; після #792 DocumentPage знову вийшов за 250 КБ.
const StandInMenuItem = lazyWithReload(async () => ({ default: (await import('@/features/standIns/StandInMenuItem')).StandInMenuItem }));
const MyStandInsDialog = lazyWithReload(async () => ({ default: (await import('@/features/standIns/MyStandInsDialog')).MyStandInsDialog }));
const SearchLauncher = lazyWithReload(async () => ({ default: (await import('@/features/search/SearchLauncher')).SearchLauncher }));
import { useSession } from '@/shared/session/useSession';
import { isCatalogResolved, language, loadCatalog, loginChosenLanguage, t } from '@/shared/i18n';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { useNavbarCollapsed } from '@/shared/theme/navbarCollapse';
import { BrandMark } from '@/shared/ui/BrandMark';
import { RouteAnnouncer } from '@/shared/ui/RouteAnnouncer';
import { UnsavedGuard } from '@/shared/ui/UnsavedGuard';
// D-471: годинник бездіяльності — лінивий чанк, як і 404: бюджет спільного чанка оболонки (D-132).
const IdleSignOut = lazyWithReload(async () => ({ default: (await import('@/shared/session/IdleSignOut')).IdleSignOut }));
import { flushUnsaved, hasUnsavedChanges } from '@/shared/ui/unsavedSources';
import { UserMenu } from '@/shared/ui/UserMenu';

import './routeTransition.css';
import './narrowShell.css';
import './appHeaderScrollLock.css';
import './navbarFooter.css';

/**
 * Ідентифікатор основного вмісту — ціль для «Пропустити навігацію» нижче.
 *
 * ⚠ `tabIndex={-1}` на самому `<AppShell.Main>` (не лише `id`): `<main>` не
 * фокусується від природи, і без цього активація посилання переносить курсор
 * лише у прокрутку/URL (`#main-content`), а фокус лишається на самому
 * посиланні — читалка й далі оголошувала б навігацію.
 */
const MainContentId = 'main-content';

/**
 * «Пропустити навігацію» (`WCAG 2.4.1 Bypass Blocks`, Q-263).
 *
 * ⛔ Не рятує лише те, що `axe`-правило `bypass` не входило в `runOnly`
 * (`src/test/a11y.ts`) — воно й не бачило проблему, тому що виправлення тоді
 * не існувало: сам гейт правило не пише, лише перевіряє. Причина дефекту —
 * `AppShell.Navbar` рендерить до 15 пунктів навігації в DOM РАНІШЕ за
 * `AppShell.Main`, і клавіатурним користувачем без читалки (моторні
 * порушення, `Tab` — єдиний спосіб пересуватись) немає як це оминути:
 * читалка вже проходить повз нав через орієнтир `<main>` (`D`/`R` у
 * NVDA/JAWS), а `Tab` — ні.
 *
 * ⚠ Прихована технікою `clip`/`position: absolute` (той самий підхід, що й
 * `@mantine/core` `VisuallyHidden` — див. `VisuallyHidden.css` пакета), а не
 * `display: none`: остання забирає елемент із дерева фокусу цілком, і
 * посилання взагалі не отримало б фокус клавіатурою. Видиме лише в фокусі —
 * інакше воно виглядало б як зайвий текст перед шапкою для тих, хто його не
 * потребує.
 *
 * ✎ `X-26`: текст — із каталогу (`nav.skipToContent`). Раніше тут був
 * англійський літерал «до окремої картки з ключем»; ця картка його й завела.
 * `t()` тут безпечний: каркас малюється лише після приватного каталогу
 * (`catalogReady` нижче).
 */
function SkipToContentLink(): JSX.Element {
  const [isFocused, setIsFocused] = useState(false);

  // Та сама техніка приховування, що й `@mantine/core` `VisuallyHidden`
  // (стиль пакета `styles/VisuallyHidden.css`) — лише додано видимий стан
  // на фокус, якого в самому `VisuallyHidden` немає.
  const hiddenStyle: CSSProperties = {
    border: 0,
    clip: 'rect(0 0 0 0)',
    height: 1,
    width: 1,
    margin: -1,
    overflow: 'hidden',
    padding: 0,
    position: 'absolute',
    whiteSpace: 'nowrap',
  };

  const visibleStyle: CSSProperties = {
    position: 'fixed',
    top: 8,
    left: 8,
    zIndex: 1000,
    padding: '8px 16px',
    background: 'var(--mantine-color-body)',
    color: 'var(--mantine-color-text)',
    border: '2px solid var(--mantine-color-brand-6)',
    borderRadius: 4,
    textDecoration: 'none',
    clip: 'auto',
    height: 'auto',
    width: 'auto',
    margin: 0,
    overflow: 'visible',
    whiteSpace: 'normal',
  };

  // ⚠ Клік/`Enter` переносить фокус ЯВНО (`main.focus()`), а не покладається
  // лише на природну навігацію браузера за фрагментом URL: остання рухає
  // фокус у ціль надійно не в кожному браузері (і не в jsdom, де побудований
  // мутаційний тест), а без фокуса на `<main>` посилання саме й не виконує
  // свою обіцянку — стрічка адреси зміниться, курсор читання лишиться на
  // місці.
  const handleActivate = (event: MouseEvent<HTMLAnchorElement>): void => {
    const main = document.getElementById(MainContentId);
    if (main === null) return;

    event.preventDefault();
    main.focus();
    window.location.hash = MainContentId;
  };

  return (
    <a
      href={`#${MainContentId}`}
      onClick={handleActivate}
      onFocus={() => setIsFocused(true)}
      onBlur={() => setIsFocused(false)}
      style={isFocused ? visibleStyle : hiddenStyle}
    >
      {t('nav.skipToContent')}
    </a>
  );
}

/**
 * Навігація.
 *
 * ⛔ Розділу «Звіти» тут немає і не буде: звітність лишається в SSRS (D-52).
 * Пункт меню, що веде в порожнечу, — це обіцянка, якої система не виконує.
 *
 * ⛔ Перелік пунктів і їхній порядок раніше жили тут власним масивом
 * (`Items`), окремо від шляхів у `router.tsx` — той самий шлях
 * (`/admin/templates`) набирався рядковим літералом у ДВОХ місцях, і нічого
 * не заважало їм розійтися. `navRoutes` (`./routes`, `PR nav-arch #1`) —
 * тепер ЄДИНИЙ реєстр: `router.tsx` бере звідти `path`/`handle` для
 * `createBrowserRouter`, навбар нижче — той самий реєстр: групи й порядок
 * пунктів — `navGroups` (UI-12, за макетом), відфільтровані за правом.
 */

/** Каркас застосунку: навігація, профіль, вміст сторінки. */
/** Тост відкладеної зміни мови (L8-17): один на раз, знімається кнопкою. */
const LanguageAfterSaveId = 'language-after-save';

/**
 * Мова сесії: обрана на екрані входу (A3) перемагає мову профілю з БД, поки профіль її не наздогнав;
 * інакше — мова профілю, а без неї — активна.
 */
function sessionLanguageOf(profileLanguage: string): string {
  const chosen = loginChosenLanguage();
  if (chosen !== null && chosen !== profileLanguage) return chosen;

  return profileLanguage.length > 0 ? profileLanguage : language();
}

/**
 * Ширина меню: повна і «лише іконки». Вузька = іконка 20 + відступи пункту
 * (`NavLink`, 2 × 12) + відступи панелі (`p="xs"`, 2 × 10).
 */
const NavbarWidth = 260;

/** Saved settings, or the texts of their language, that do not come must not keep the person out: the page opens in the language of the profile. */
const LongestLanguageWaitMs = 3_000;

const NavbarIconsOnlyWidth = 64;

/**
 * Кнопка виходу із симуляції — лінивим чанком (UI-12, бюджет `D-132`).
 *
 * ⚠ Вона потрібна лише в сеансі симуляції, а статичний імпорт тягнув у
 * вхідний чанк увесь `SimulationPanel` разом із `ReasonModal` — до КОЖНОГО
 * маршруту. Групи меню коштували вхідному чанку +0.8 КБ; цей винос їх покриває.
 */
const EndSimulationButton = lazyWithReload(() =>
  import('@/features/security/SimulationPanel').then((module) => ({ default: module.EndSimulationButton })),
);

/** Ідентифікатор списку пунктів меню — ціль `aria-controls` кнопки згортання. */
const NavbarItemsId = 'app-navbar-items';

/** Ідентифікатор панелі меню — ціль `aria-controls` бургера (CL-16, B-5). */
const NavbarPanelId = 'app-navbar';

export function AppLayout(): JSX.Element {
  const [opened, { toggle, close }] = useDisclosure();
  const burgerRef = useRef<HTMLButtonElement>(null);
  // ⚠ Синхронно з першого рендера (не в ефекті): інакше після F5 меню спершу
  // малювалося б широким і стрибало у вузьке — зсув усієї сторінки (CLS).
  const desktop = useMediaQuery(NavbarDesktopQuery, true, { getInitialValueInEffect: false }) === true;
  // На мобільному меню — шухляда на всю ширину; «лише іконки» там не діє.
  const iconsOnly = useNavbarCollapsed() && desktop;

  // CL-16 (B-5): Esc закриває мобільне меню і повертає фокус на бургер (раніше — лише повторний клік).
  // Не чіпаємо Esc, який уже обробив хтось інший (модалка, випадне меню, поле).
  useEffect(() => {
    if (!opened || desktop) {
      return undefined;
    }

    const onKeyDown = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape' || event.defaultPrevented) {
        return;
      }

      close();
      burgerRef.current?.focus();
    };

    document.addEventListener('keydown', onKeyDown);

    return () => document.removeEventListener('keydown', onKeyDown);
  }, [opened, desktop, close]);

  const session = useSession();
  const location = useLocation();

  /*
   * Побічні ефекти зміни маршруту (`PR nav-arch #7`): `document.title`,
   * резервний фокус на `<main>`, CSS-перехід контейнера `<Outlet/>`.
   *
   * ⛔ Викликається БЕЗУМОВНО, до обох ранніх `return` нижче (правила
   * хуків) — навіть коли сесія ще вантажиться чи помилка (нижче), сам гак
   * не звертається до `me`/`session.data`, лише до `useMatches()`/
   * `useLocation()`/`useQueryClient()`, тож викликати його для «порожнього»
   * проміжного рендера безпечно.
   */
  const transitionRef = useRouteTransitionFocus(MainContentId);

  // ⛔ `R-19`/`X-09`: `/documents/abc` — неіснуюча сторінка, а не документ,
  // що «не знайшовся» на сервері. Сторінку не монтуємо зовсім — інакше вона
  // встигає піти запитами на `…/NaN`. Хук — до ранніх `return` (правила хуків).
  const malformedPath = hasMalformedParam(useMatches());

  // Перемальовує каркас і сторінку, коли приватний каталог доїхав.
  useCatalog();

  // ⛔ T3-02: після зміни мови каркас перекладався, а ВІДКРИТА сторінка — ні, до F5. Елемент
  // сторінки (`<Outlet/>`) для React той самий, тож без підписки на каталог вона не перемальовується.
  // Тому сторінка монтується заново, коли ПРИВАТНИЙ каталог нової мови вже розв'язано (ключ — мова
  // останнього розв'язаного каталогу, а не `language()`: інакше сторінка змонтувалась би зі старим
  // текстом, а каталог доїхав би вже без неї). Рішення дизайну: remount, а не підписка кожної сторінки;
  // зміна мови — рідкісна дія, а редагована комірка при відкритті меню вже зафіксована.
  const activeLanguage = language();
  const [pageLanguage, setPageLanguage] = useState(activeLanguage);
  const remountDue = pageLanguage !== activeLanguage && isCatalogResolved(activeLanguage, 'private');
  // ⛔ Незбережений ввід (сітка, шапка, гранти) remount знищив би. Брудний стан — спершу зберегти
  // (`flushUnsaved`, як при виході зі сторінки); не вдалося — сторінка лишається старою мовою, але
  // ввід цілий (безпечний бік помилки).
  const remountBlocked = remountDue && hasUnsavedChanges();
  if (remountDue && !remountBlocked) {
    setPageLanguage(activeLanguage);
  }
  useEffect(() => {
    if (!remountBlocked) return;

    let live = true;
    void flushUnsaved().then((saved) => {
      if (!live) return;
      if (saved) {
        setPageLanguage(activeLanguage);
        return;
      }

      // ⛔ AN-39 / L8-17: доти - тиша: перемикач показував нову мову, сторінка лишалась
      // старою, і ніщо не пояснювало чому (зберегти не дала утримана відмовою правка).
      //
      // ⛔ Рев'ю AN-39b P2-1: перемальовувати САМЕ, щойно незбереженого не лишилось, не можна -
      // remount настав би посеред роботи (набране у відкритому редакторі наступної комірки й
      // історія Undo зникли б: редактор не є джерелом незбереженого). Тому перемикає людина -
      // кнопкою «Перемкнути зараз», коли сама готова.
      notifications.show({
        id: LanguageAfterSaveId,
        color: 'statusWarning',
        autoClose: false,
        message: (
          <Stack gap="xs" align="flex-start">
            <Text size="sm">{t('app.languageAfterSave')}</Text>
            <Button
              size="xs"
              variant="light"
              onClick={() => {
                // Знову спершу зберегти: між тостом і кліком могло з'явитися нове набране.
                void (hasUnsavedChanges() ? flushUnsaved() : Promise.resolve(true)).then((ok) => {
                  if (!ok) return;
                  notifications.hide(LanguageAfterSaveId);
                  setPageLanguage(language());
                });
              }}
            >
              {t('app.languageSwitchNow')}
            </Button>
          </Stack>
        ),
      });
    });

    return () => {
      live = false;
    };
  }, [remountBlocked, activeLanguage]);

  // Сторінка вже мовою перемикача (змінили мову ще раз, чи перемкнули кнопкою) - тост зайвий.
  useEffect(() => {
    if (pageLanguage === activeLanguage) notifications.hide(LanguageAfterSaveId);
  }, [pageLanguage, activeLanguage]);

  const me = session.data;

  // Налаштування користувача з сервера (`BE-20`) — лише після входу.
  // ⚠ Повернене число раніше йшло в `key={preferencesGeneration}` на
  // `UserMenu` нижче: форсований ремонт, щоб перемикач щільності перечитав
  // значення, яке приїхало з сервера ПІСЛЯ першого рендера. Хак губив
  // відкритий стан `Menu` щоразу, коли синхронізація приходила, поки меню
  // було відкрите. `UserMenu` тепер підписаний на щільність сам
  // (`useDensity()`, `shared/theme/preferences.ts`) — виклик лишається
  // лише заради побічного ефекту синхронізації з сервером.
  // A3/A4-01: мова, обрана на екрані входу, іде на сервер (`PUT …/language`) і позначає ключ «зміненим».
  // ⛔ Без порівняння з `me.language`: збережений у налаштуваннях вибір (`en`) може відрізнятися від
  // профілю (`ru`) — тоді вибір на логіні, що збігається з профілем, не позначав ключ, і значення
  // налаштувань перекривало його. Дубль запису відсікає `PreferenceSync.changed` (`known`).
  const loginChoice = loginChosenLanguage();
  const [standInsOpen, setStandInsOpen] = useState(false);
  // The menu that opened the dialog is already closed, so the focus is put back on its button here.
  const closeStandIns = (): void => {
    setStandInsOpen(false);
    window.setTimeout(() => document.querySelector('.ecr-user-name')?.closest('button')?.focus(), 0);
  };
  const [languageKnown, setLanguageKnown] = useState(false);
  const languageSettled = useCallback(() => setLanguageKnown(true), []);
  const [waited, setWaited] = useState(false);
  const signedIn = me !== undefined;
  useEffect(() => {
    if (!signedIn) return undefined;
    const timer = setTimeout(() => setWaited(true), LongestLanguageWaitMs);

    return () => clearTimeout(timer);
  }, [signedIn]);
  usePreferenceSync(me !== undefined, me !== undefined ? loginChoice : null, languageSettled);

  // Приватний каталог рядків тягнеться після входу і мовою сесії (D-114).
  useEffect(() => {
    if (me === undefined) return;

    void loadCatalog(sessionLanguageOf(me.language), 'private');
  }, [me]);

  // ⛔ Ані профіль, ані приватний каталог іще не приїхали — тексту немає.
  // `t('app.loading')` тут показав би `⟦app.loading⟧`: цей ключ живе в
  // ПУБЛІЧНІЙ області, якої на цьому шляху ніхто не вантажив (`D-138`).
  //
  // fx-first-request-language: the language of the person must be known too. It comes with the settings, not with the profile: a page opened
  // earlier asked the server in the language of the profile (`en`), and the answer stayed English. Settings and texts are asked for at
  // the same time, so an ordinary opening is not longer and sends no more requests. One rule for all requests, not a list.
  // Only until the page is first shown: a language chosen later never takes an open page away.
  const [shown, setShown] = useState(false);
  // After the longest wait, as before this rule: as soon as the texts of the profile's language are there (the settings or their texts did not answer).
  const ready =
    me === undefined ||
    (languageKnown && isCatalogResolved(language(), 'private')) ||
    (waited && isCatalogResolved(sessionLanguageOf(me.language), 'private'));
  useEffect(() => {
    if (ready && me !== undefined) setShown(true);
  }, [ready, me]);

  if (session.isPending || !(ready || shown)) {
    return (
      <Center p="md">
        <Loader size="sm" />
      </Center>
    );
  }

  // ⛔ L9-05: на вхід — лише коли профілю немає ЗОВСІМ. Невдалий ФОНОВИЙ
  // перезапит `/me` (502 під час перезапуску служби, обрив VPN) лишає `data`, і
  // TanStack ставить `isError` поверх неї: редирект тут викидав би з живого
  // cookie-сеансу разом із незбереженими чернетками. Справжній `401` і так
  // перехоплює `apiFetch`. `from` — у `?from=`: саме його читає `LoginPage`.
  if (session.isLoadingError || me === undefined) {
    return <Navigate to={`/login?from=${encodeURIComponent(location.pathname + location.search)}`} replace />;
  }

  // ⛔ Разовий пароль закриває все, крім його зміни (ФВ-6.18): інакше
  // користувач працював би з тимчасовим паролем, який знає той, хто його видав.
  if (me.mustChangePassword && location.pathname !== '/change-password') {
    return <Navigate to="/change-password" replace />;
  }

  // T1-15 (б): пунктів меню під примусовою зміною пароля немає зовсім.
  const navGroupsForMe = visibleNavGroups(me);

  return (
    <>
      {/*
       * Відновлення позиції скролу (`PR nav-arch #2`).
       *
       * ⚠ Один екземпляр на весь застосунок, на КОРЕНЕВОМУ layout-маршруті
       * (`AppLayout` — елемент `path: '/'` у `router.tsx`), а не на кожному
       * вкладеному рівні: `ScrollRestoration` сам стежить за ВСІМА змінами
       * локації через контекст роутера, і другий екземпляр глибше в дереві
       * (`AdminLayout`, `TemplateVersionLayout`) не додав би нової поведінки
       * — лише повторно підписався б на той самий стан. `RouterProvider`
       * (`App.tsx`) сам по собі НЕ layout-маршрут (не рендерить `Outlet`),
       * тому компонент не може стояти там: йому потрібен контекст усередині
       * дерева маршрутів, а `AppLayout` — єдиний батько, що завжди
       * змонтований для будь-якого автентифікованого маршруту застосунку
       * (`/login` — виняток, поза цим деревом, і не має довгих списків для
       * відновлення).
       *
       * ⛔ Не всередині `<Suspense>` навколо `<Outlet/>` нижче: інакше під
       * час підвантаження чанка нового маршруту компонент на мить
       * розмонтовувався б разом із дочірнім деревом і саме в цю мить
       * пропускав би подію зміни локації, яку мав відновити.
       */}
      <AppScrollRestoration />

      {/*
       * Вихід із документа з незбереженими правками (`D14-12` крок 3,
       * `D15` `UI-00`).
       *
       * ⚠ Тут — з ТІЄЇ САМОЇ причини, що й `<ScrollRestoration/>` вище, і
       * аргумент не треба вигадувати заново: `useBlocker` усередині компонента
       * так само потребує контексту роутера й так само має бути ОДИН на
       * застосунок. `App.tsx` не підходить із тієї ж причини — `RouterProvider`
       * не layout-маршрут; `AppLayout` — єдиний батько, завжди змонтований для
       * будь-якого автентифікованого маршруту.
       *
       * ⚠ Один екземпляр, а не «по одному на сторінку, що редагує»: кожен
       * `useBlocker` реєструє в роутері ВЛАСНИЙ блокувальник, а роутер
       * підтримує рівно один активний — другий екземпляр у дереві означав би
       * попередження й непередбачуваний вибір того, хто спрацює.
       *
       * ⛔ Поза `<Suspense>` навколо `<Outlet/>` — теж навмисно, і причина та
       * сама, що в сусідів: компонент, який розмонтовується на час
       * підвантаження чанка, зніме свій блокувальник саме в ту мить, коли
       * навігація й відбувається.
       */}
      <UnsavedGuard />

      {/* D-471: вихід після бездіяльності — один годинник на застосунок, спільний для вкладок. */}
      <Suspense fallback={null}>
        <IdleSignOut minutes={me.idleTimeoutMinutes ?? 30} />
      </Suspense>

      <AppShell
        // UI-32: смуга 40 px, як у макеті (`.app{grid-template-rows:40px …}`); контроли в ній —
        // висоти `--ecr-ctl-height` (28/36), тож уміщаються в обох щільностях.
        header={{ height: 40 }}
        navbar={{
          width: iconsOnly ? NavbarIconsOnlyWidth : NavbarWidth,
          breakpoint: NavbarDesktopBreakpoint,
          // T1-15 (б): під примусовою зміною пароля меню не потрібне — усі API дають 428.
          collapsed: { mobile: !opened || me.mustChangePassword, desktop: me.mustChangePassword },
        }}
        padding="md"
      >
        {/*
         * ПЕРШИЙ фокусований елемент на сторінці (Q-263) — раніше за Burger,
         * бейдж симуляції й пункти навігації нижче. Порядок у розмітці тут —
         * це і є порядок `Tab`, тож переставляти цей блок нижче за
         * `AppShell.Header`/`AppShell.Navbar` означало б повернути дефект.
         */}
        <SkipToContentLink />

        {/* Одна область оголошень на весь застосунок (ФВ-14.19). */}
        <RouteAnnouncer />

        {/* `UI-42`: клас — для правил вузького екрана (`narrowShell.css`). */}
        <AppShell.Header className="ecr-app-header">
          <Group h="100%" px="md" justify="space-between" wrap="nowrap">
            <Group gap="sm" wrap="nowrap" className="ecr-topbar-start">
              {!me.mustChangePassword && !desktop && (
                <Burger
                  ref={burgerRef}
                  aria-expanded={opened}
                  aria-controls={NavbarPanelId}
                  opened={opened}
                  onClick={toggle}
                  size="sm"
                  className="ecr-burger"
                  aria-label={t('nav.menu')}
                />
              )}
              {/* ⚠ Знак — оздоба (`aria-hidden`), назва поруч — текст.
                  Зчитувач екрана має прочитати «ECR Web» рівно один раз. */}
              <Group gap="xs" wrap="nowrap">
                <BrandMark />
                {/* `UI-42`: на вузькому екрані підпис лише для читалки (макет ховає `.logo-t`). */}
                <Group gap="xs" wrap="nowrap" className="ecr-brand-text">
                  <Text fw={700} c="brand.8" darkHidden>
                    ECR
                  </Text>
                  <Text fw={700} c="brand.2" lightHidden>
                    ECR
                  </Text>
                  <Text fw={500} c="brand.5" darkHidden>
                    Web
                  </Text>
                  <Text fw={500} c="brand.4" lightHidden>
                    Web
                  </Text>
                </Group>
              </Group>
              {/*
               * UI-32: крихти — у верхній смузі поруч із логотипом, на КОЖНОМУ екрані
               * (макет, KIT §1.5: «Крихти живуть у верхній смузі (їх малює оболонка)»).
               * ⚠ Досі ОДИН екземпляр на застосунок (`PR nav-arch #3`) — лише в шапці,
               * поза `<Suspense>` навколо `<Outlet/>`: крихти не блимають, поки
               * вантажиться чанк наступної сторінки.
               */}
              <Breadcrumbs />
            </Group>

            <Group gap="xs" wrap="nowrap">
              {/* ⚠ Сеанс симуляції видно ЗАВЖДИ і помітно: адміністратор, який
                  забув, що дивиться чужими правами, ухвалює рішення про чужий
                  доступ, дивлячись не на свої можливості (ФВ-6.16a). */}
              {me.isSimulation && (
                <>
                  <Badge color="statusWarning" variant="filled" data-simulation="">
                    {/* ⚠ Ім'я, а не номер (V-06): «Viewing as 17» нічого не каже. */}
                    {t('app.simulating', { user: me.simulatedForUserName ?? me.simulatedForUserId ?? '—' })}
                  </Badge>

                  {/* ⛔ Вихід стоїть ПОРУЧ із баджем. Саме тут користувач
                      помічає, що дивиться чужими правами, і саме тут має
                      бути вихід: інакше єдиним способом завершити сеанс
                      лишався б вихід із системи. */}
                  <Suspense fallback={null}>
                    <EndSimulationButton sessionId={me.simulationSessionId ?? null} />
                  </Suspense>
                </>
              )}
              {/* ⛔ A2-06: під примусовою зміною пароля пошуку й «My tasks» немає зовсім, як і меню
                  (T1-15 (б)): кожен їхній запит дає 428, а «My tasks» ще й опитує `/api/v1/jobs`
                  кожні 3–30 с, доки людина набирає новий пароль. Лишається лише меню профілю з
                  виходом. */}
              {!me.mustChangePassword && (
                <>
                  {/* Командна палітра (UI-30) і пошук даних (BE-19): у статичному бандлі —
                      лише кнопка й Ctrl+K. Екрани — ті самі групи, що й меню. */}
                  <Suspense fallback={null}>
                    <SearchLauncher groups={navGroupsForMe} />
                  </Suspense>

                  {/* ⛔ «My tasks» (UI-07, UX-09) — БЕЗ перевірки права, навмисно:
                      директива №15, бекенд §BE-08 — «шухляда «My tasks» у шапці
                      (усі ролі)». Чужого тут не видно за побудовою: запит іде з
                      `mine=true`, і власника бере сервер із сеансу, не клієнт із
                      параметра (`Q-156`). Умова права сховала б перелік саме від
                      тих, заради кого він існує. У статичному бандлі — лише кнопка
                      й лічильник; шухляда — динамічним `import()`, як палітра. */}
                  <Suspense fallback={null}>
                    {/* «My tasks» і поруч «Справка» (`HelpButton`) — один лінивий компонент. */}
                    <HeaderLaunchers />
                  </Suspense>
                </>
              )}
              <UserMenu
                userName={me.userName ?? '—'}
                changePasswordPath={routes.changePassword.path}
                items={
                  me.isSimulation ? null : (
                    <Suspense fallback={null}>
                      <StandInMenuItem onOpen={() => setStandInsOpen(true)} />
                    </Suspense>
                  )
                }
              />
              {standInsOpen ? (
                <Suspense fallback={null}>
                  <MyStandInsDialog userId={me.userId} onClose={closeStandIns} />
                </Suspense>
              ) : null}
            </Group>
          </Group>
        </AppShell.Header>

        <AppShell.Navbar p="xs" id={NavbarPanelId}>
          <AppShell.Section grow component={ScrollArea} type="auto" id={NavbarItemsId}>
            {/* T1-15 (б): пунктів меню під примусовою зміною пароля немає зовсім —
                згорнута панель лишала б їх у дереві й у порядку Tab. */}
            {/* UI-12: пункти — групами Work · Configure · Access · Operate (`navGroups`,
                макет); група без жодного дозволеного пункту не малюється. */}
            {navGroupsForMe.map((group, index) => (
              <NavGroupSection key={group.id} group={group} first={index === 0} collapsed={iconsOnly}>
                {group.items.map((route) => (
                  // Фільтр ховає пункти навігації, на які немає права: нема
                  // сенсу пропонувати тиснути те, що все одно дасть 403. Той
                  // самий фільтр одночасно захищає прогрів за наміром (`PR nav-arch #5`):
                  // пункту без права тут просто НЕМА в дереві, тож немає й
                  // елемента, на який можна навести курсор/фокус, — прогрів
                  // для нього фізично не може спрацювати. Іконка (`PR
                  // nav-icons`, `handle.icon`/`navIcons.tsx`) — тепер
                  // відповідальність самого `NavRouteLink`, не цього рендера:
                  // компонент, що керує `leftSection`, і компонент, що
                  // прикріплює обробники наміру, — один і той самий елемент
                  // `NavLink`, тож два окремих місця виклику розійшлися б.
                  <NavRouteLink
                    key={route.path}
                    route={route}
                    label={t(route.handle.labelKey)}
                    active={location.pathname === route.path}
                    collapsed={iconsOnly}
                  />
                ))}
              </NavGroupSection>
            ))}
          </AppShell.Section>
          {!me.mustChangePassword && desktop && (
            <AppShell.Section pt="xs" className="ecr-nav-footer" data-nav-footer="">
              <NavbarCollapseToggle collapsed={iconsOnly} controls={NavbarItemsId} />
            </AppShell.Section>
          )}
        </AppShell.Navbar>

        <AppShell.Main id={MainContentId} tabIndex={-1}>
          {/*
           * `tabIndex={-1}` існує ЛИШЕ заради «Пропустити навігацію» вище
           * (Q-263): `<main>` сам по собі не фокусується, і без цього
           * активація посилання переносила б лише скрол/URL-хеш, а фокус
           * лишався б на самому посиланні.
           */}
          {/*
           * ⚠ Власна межа очікування, а не запасна. Без неї застосунок НЕ
           * падає — `RouterProvider` має власну, — але її запасним вмістом є
           * порожнеча: при завантаженні чанка маршруту область змісту просто
           * зникає. Перевірено прибиранням цієї межі: сторінка рендериться, і
           * саме тому дефект такого роду не помітили б у тесті.
           *
           * ⚠ Межа стоїть НАВКОЛО `<Outlet/>`, а не навколо всього застосунку:
           * інакше кожен перехід гасив би шапку й навігацію разом зі змістом, і
           * екран блимав би цілком там, де змінюється сама лише середина.
           */}
          {session.isRefetchError && (
            <Alert color="yellow" role="status" mb="sm" data-session-refetch-error>
              {t('err.http.unavailable')}
            </Alert>
          )}
          {/* ✎ P7b: вікно нічного перенесення року в архів — усім, хто увійшов (оголошення / пауза). */}
          <MaintenanceBanner enabled={!me.mustChangePassword} />

          {/*
           * Контейнер переходу (`PR nav-arch #7`, директива B6/D) — ВСЕРЕДИНІ
           * межі очікування вище нема сенсу: анімується лише зміна МАРШРУТУ
           * (`useRouteTransitionFocus`, ключ — `location.pathname`), а
           * `Breadcrumbs`/`ScrollRestoration` навмисно лишаються поза цим
           * div (той самий аргумент, що й для меж очікування вище — інакше
           * кожен перехід чіпав би те, що не повинен).
           *
           * ⚠ Клас-«вмикач» (`ecr-route-transition--enter`) додається й
           * знімається САМИМ гаком через `ref`, не пропом: React не
           * перемальовує розмітку заради самої лише анімації, а
           * `classList`/`style.setProperty` тут — навмисний вихід за межі
           * React, той самий клас прийомів, що й `applyDensity()`
           * (`shared/theme/preferences.ts`).
           */}
          <div ref={transitionRef} className={routeTransitionClassName}>
            <Suspense key={pageLanguage} fallback={<RouteFallback />}>
              {malformedPath ? <NotFoundPage /> : <Outlet />}
            </Suspense>
          </div>
        </AppShell.Main>
      </AppShell>
    </>
  );
}

/**
 * Заглушка на час завантаження чанка маршруту (`PR nav-arch #6`, розділи
 * B3/C1 директиви: «skeleton у формі майбутнього layout'а», не один
 * загальний вигляд на всі ~23 маршрути).
 *
 * ⚠ Форма читається з `handle.skeletonShape` НАЙГЛИБШОГО матчу поточної
 * адреси (`useMatches()`), а не переданого пропа: той самий прийом, що вже
 * несуть `<Breadcrumbs/>` і `<ScrollRestoration/>` поруч (`PR #2`/`#3`) — під
 * час підвантаження чанка `useMatches()` вже знає, ЯКИЙ маршрут зіставлено
 * (зіставлення за шаблоном шляху не чекає на компонент), тож форму можна
 * визначити ще до того, як сама сторінка домонтується.
 *
 * ⚠ Записи БЕЗ `skeletonShape` (більшість реєстру — картка свідомо охопила
 * представницьку вибірку, не всі маршрути, `Q-282`) отримують той самий
 * ЗАГАЛЬНИЙ скелет (`GenericRouteSkeleton`), що існував до цієї картки:
 * відсутність поля — не регрес.
 */
function RouteFallback(): JSX.Element {
  const matches = useMatches();
  const shape = deepestSkeletonShape(matches);

  if (shape === 'table') return <TableRouteSkeleton />;
  if (shape === 'form') return <FormRouteSkeleton />;
  if (shape === 'dashboard') return <DashboardRouteSkeleton />;

  return <GenericRouteSkeleton />;
}

/** Ціле додатне число без знаків і пробілів — єдина форма ідентифікатора в адресі. */
const NumericSegment = /^\d+$/;

/**
 * Чи має БУДЬ-ЯКИЙ збіг параметр, що мусить бути числом, а ним не є
 * (`routes.ts` → `handle.numericParams`).
 *
 * ⛔ L9-14: читати лише лист — замало. Картка шаблону (`/admin/templates/:id`)
 * — індексний лист БЕЗ `handle` (`router.tsx` пояснює, чому), тож її `:id`
 * оголошує вузол секції над нею. Перевірка лише листа пропускала
 * `/admin/templates/abc`, і картка йшла запитами на `…/templates/NaN`.
 */
function hasMalformedParam(matches: ReturnType<typeof useMatches>): boolean {
  return matches.some(
    (match) =>
      isRouteHandle(match.handle) &&
      (match.handle.numericParams ?? []).some(
        (name) => !NumericSegment.test(match.params[name] ?? ''),
      ),
  );
}

/**
 * Форма скелета найглибшого матчу, що її оголосив (перший знайдений, рахуючи
 * від листа до кореня): той самий порядок пошуку, що логічно веде
 * breadcrumbs-резолвер — найближчий до листа запис реєстру описує сторінку
 * точніше за проміжний layout (`AdminLayout`/`TemplateVersionLayout` не
 * несуть власного `handle.skeletonShape` — голий `Outlet`, нічого показувати).
 */
function deepestSkeletonShape(
  matches: ReturnType<typeof useMatches>,
): RouteHandle['skeletonShape'] {
  for (let index = matches.length - 1; index >= 0; index -= 1) {
    const handle = matches[index]?.handle;
    if (isRouteHandle(handle) && handle.skeletonShape !== undefined) {
      return handle.skeletonShape;
    }
  }

  return undefined;
}

/**
 * Скелет-«заголовок + перелік» — найпоширеніша форма застосунку (`home`,
 * `myGroups`, `adminSecurity`): рядок заголовка й дій (`PageHeader.tsx`:
 * `Group justify="space-between"`), під ним — рядки таблиці.
 */
function TableRouteSkeleton(): JSX.Element {
  return (
    <Stack gap="xs" aria-busy="true" data-testid="route-skeleton-table">
      <Group justify="space-between" mb="xs">
        <Skeleton height={28} width="30%" radius="sm" />
        <Skeleton height={28} width={96} radius="sm" />
      </Group>
      <Skeleton height={24} radius="sm" />
      {Array.from({ length: 6 }, (_, index) => (
        <Skeleton key={index} height={20} radius="sm" />
      ))}
    </Stack>
  );
}

/**
 * Скелет-«форма/деталь» (`adminTemplateVersion`): заголовок і кілька
 * товщих блоків замість тонких рядків таблиці — наближено до розгорнутих
 * секцій (`Accordion`) `TemplateVersionPage`, чия власна `AsyncBoundary`
 * теж позначена `skeleton="form"`.
 */
function FormRouteSkeleton(): JSX.Element {
  return (
    <Stack gap="sm" aria-busy="true" data-testid="route-skeleton-form">
      <Group justify="space-between" mb="xs">
        <Skeleton height={28} width="30%" radius="sm" />
        <Skeleton height={28} width={160} radius="sm" />
      </Group>
      {Array.from({ length: 3 }, (_, index) => (
        <Skeleton key={index} height={64} radius="sm" />
      ))}
    </Stack>
  );
}

/**
 * Скелет-«дашборд» (`adminHealth`): сітка карток, не таблиця — єдиний
 * маршрут застосунку такої форми (`SimpleGrid`, `HealthPage.tsx`), і саме
 * тому представницька вибірка цієї картки включає його окремо.
 */
function DashboardRouteSkeleton(): JSX.Element {
  return (
    <Stack gap="md" aria-busy="true" data-testid="route-skeleton-dashboard">
      <Group justify="space-between" mb="xs">
        <Skeleton height={28} width="30%" radius="sm" />
        <Skeleton height={22} width={72} radius="xl" />
      </Group>
      <SimpleGrid cols={{ base: 1, md: 3 }}>
        {Array.from({ length: 3 }, (_, index) => (
          <Skeleton key={index} height={72} radius="sm" />
        ))}
      </SimpleGrid>
      <Skeleton height={20} width="20%" radius="sm" />
      <Skeleton height={96} radius="sm" />
    </Stack>
  );
}

/**
 * Загальний скелет — незмінний вигляд, що існував до цієї картки
 * (`Q-281`): заголовок і три смуги, для КОЖНОГО маршруту без явного
 * `handle.skeletonShape`.
 *
 * ⚠ Скелет, а не спінер (`ФВ-14.25`): майже кожен екран системи — це заголовок
 * і таблиця під ним, і показати саме цю форму чесніше, ніж крутити коло.
 */
function GenericRouteSkeleton(): JSX.Element {
  return (
    <Stack gap="xs" aria-busy="true" data-testid="route-skeleton-generic">
      <Skeleton height={28} width="30%" radius="sm" />
      <Skeleton height={24} radius="sm" />
      <Skeleton height={24} radius="sm" />
      <Skeleton height={24} radius="sm" />
    </Stack>
  );
}
