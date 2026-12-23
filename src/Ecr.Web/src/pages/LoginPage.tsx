import { useId, useState, type JSX, type KeyboardEvent } from 'react';
import {
  Alert,
  Box,
  Button,
  Card,
  Center,
  Divider,
  Group,
  Loader,
  NativeSelect,
  PasswordInput,
  Stack,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { BrandMark } from '@/shared/ui/BrandMark';
import { useNavigate, useSearchParams } from 'react-router-dom';
import { apiFetch, EcrApiError, LOGIN_IDLE_MINUTES_PARAM, LOGIN_REASON_PARAM } from '@/api/client';
import { forgetIdleSignOut, readIdleSignOut } from '@/shared/session/idleMarker';
import type { CurrentUserDto, LocalLoginRequest } from '@/api/types';
import {
  anyLostEdits,
  clearLostEdits,
  peekLostEdits,
  restorableCount,
  type LostEdits,
} from '@/features/grid/lostEdits';
import { safeReturnPath } from '@/shared/safeReturnPath';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { passwordToggleProps } from '@/shared/ui/a11yLabels';
import { useTranslatedLanguages } from '@/shared/ui/LanguageSwitcher';
import {
  catalogFailure,
  isCatalogFailed,
  isCatalogResolved,
  isCatalogRetrying,
  loadCatalog,
  markLoginChosenLanguage,
  preferredLanguage,
  setLanguage,
  t,
} from '@/shared/i18n';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { usePublicBootstrap } from '@/features/public/api';
import { routes } from '@/app/routes';
import { useEffect } from 'react';
import { announceSessionChange } from '@/shared/session/sessionChannel';

/**
 * Помилка «каталог перекладів не завантажився» (`D-138`).
 *
 * ⛔ Текст ЖОРСТКО закодований, а не з `t()`: якщо не завантажився сам
 * каталог, будь-який виклик `t('...')` тут повернув би позначений ключ
 * (`⟦...⟧`) замість пояснення причини — рівно той дефект, від якого це
 * повідомлення й рятує. `EcrApiError` узято тому, що `ErrorAlert` показує
 * `problem.title`/`message` напряму, у ЦЕЙ каталог не заглядаючи.
 *
 * ✎ `X-26`: літерал англійською — мовою за замовчуванням (`DefaultLanguage`).
 * Тут стояла українська, якої серед мов продукту немає взагалі (`D-95`).
 */
const CATALOG_LOAD_FAILED = new EcrApiError({
  title: 'Interface texts could not be loaded',
  status: 0,
  errorCode: 'ECR-I18N-CATALOG-FAILED',
  correlationId: '-',
  detail: 'The interface text catalogue did not load. Check the network connection and reload the page.',
});

/**
 * Каталог не завантажився, бо СЕРВЕР ЗАЙНЯТИЙ (`429`/`503` з `Retry-After`) і автоматичні повтори вичерпано
 * (PSS-29, e2e RC #988).
 *
 * ⛔ Не `CATALOG_LOAD_FAILED`: «перевірте мережеве з'єднання» тут — неправда. Мережа справна, сервер прямо
 * відповів і сказав, коли приходити. Порада, що відправляє людину до мережевого адміністратора, гірша за
 * відсутність поради.
 *
 * ⚠ Літерали англійською — з тієї самої причини, що й `CATALOG_LOAD_FAILED`: каталогу на цьому екрані
 * за визначенням немає, `t()` дав би `⟦…⟧`. `status: 0` — клієнтська відмова: `ErrorAlert` показує
 * `detail` як є (`problemText.mayShowDetail`).
 */
function catalogBusyError(retryAfterSeconds: number | null): EcrApiError {
  return new EcrApiError({
    title: 'The server is busy',
    status: 0,
    errorCode: 'ECR-I18N-CATALOG-BUSY',
    correlationId: '-',
    detail:
      retryAfterSeconds !== null && retryAfterSeconds > 0
        ? `Too many people are opening the application right now. Try again in ${retryAfterSeconds} s.`
        : 'Too many people are opening the application right now. Try again in a moment.',
  });
}

/** Підпис під спінером, поки каталог чекає автоматичного повтору (літерал — та сама причина, що вище). */
const CATALOG_BUSY_RETRYING = 'The server is busy. Retrying automatically…';

/** Кнопка ручного повтору на екрані «сервер зайнятий» (літерал — та сама причина). */
const CATALOG_TRY_AGAIN = 'Try again';

/**
 * Аргументи для кнопки-тумблера видимості пароля (`Q-260`).
 *
 * ⛔ Mantine ставить на цю кнопку `aria-hidden="true"` і `tabIndex={-1}` за
 * замовчуванням, доки `visibilityToggleButtonProps` цього не перекриє
 * (`PasswordInput.mjs`) — сама наявність об'єкта вже знімає `aria-hidden`, а
 * явний `tabIndex: 0` повертає зупинку табом. Без цього тумблер існував лише
 * для миші: клавіатура й читалка його не бачили взагалі.
 *
 * ✎ `X-26`: напис — із каталогу (`common.togglePasswordVisibility`, публічна
 * область) з англійським запасним на випадок, коли каталог не доїхав
 * (`a11yLabels.ts`); раніше — англійський літерал для всіх мов.
 */

/**
 * Підпис перемикача мови на екрані входу (`BE-07`).
 *
 * ⛔ ЛІТЕРАЛ, а не `t('profile.language')`, і причина конкретна, а не
 * «ще один виняток». Цей ключ заведений у `09-seed.sql` з областю **1
 * (private)**, тобто в публічний зріз каталогу він не потрапляє за
 * визначенням (`D-114`): на екрані входу `t()` повернув би позначений ключ
 * `⟦profile.language⟧` — рівно те, від чого рятує `D-138`. Завести окремий
 * публічний ключ — один рядок сіду, і він СВІДОМО відкладений: `09-seed.sql`
 * зараз змінює інша гілка (#368), а два записи в той самий `MERGE` дають
 * конфлікт заради підпису, якого ніхто не бачить (перемикач має видиму
 * назву мови в кожному пункті).
 *
 * ⚠ Тому підпис лише для читалки: `aria-label`, без видимого тексту.
 */
const LANGUAGE_LABEL = 'Interface language';

/*
 * Пропозиція повернути незбережені правки (`features/grid/lostEdits.ts`).
 *
 * ⚠ Ключі `login.restoreEdits.title`, `login.restoreEdits.text` ({count},
 * {documentId}), `login.restoreEdits.continue`, `login.restoreEdits.discard` —
 * область public; рядки сіду заводить інтегратор.
 *
 * ✎ Попередні ключі `login.lostEdits.*` більше не використовуються: вони
 * повідомляли «правки втрачено, введіть їх заново», а слід тепер несе самі
 * правки й пропонує їх ПОВЕРНУТИ. Лишити старий текст над новою кнопкою
 * означало б збрехати про те, що станеться після натискання.
 */

/** Слід саме цього користувача — `userId` з профілю щойно відкритої сесії. */
async function ownLostEdits(): Promise<{ userId: number; edits: LostEdits } | null> {
  try {
    const me = await apiFetch<CurrentUserDto>('/api/v1/me');
    const edits = peekLostEdits(me.userId);

    // ⛔ Слід із нульовим відновлюваним вмістом не показується: банер
    // «Відновити 0 змін» обіцяє дію, якої не буде.
    // ⛔ An unconfirmed trace (the page left before the answer) is not shown either: the edits may already be on the
    // server, and only the document can compare them (`RestoreEditsBanner`).
    return edits === null || edits.unconfirmed === true || restorableCount(edits) === 0
      ? null
      : { userId: me.userId, edits };
  } catch {
    return null;
  }
}

/**
 * Пояснення, чому людину повернули на вхід після обриву сесії.
 *
 * ⚠ Ключ `login.sessionInvalidated` має бути в ПУБЛІЧНОМУ зрізі сіду (0):
 * рядок заводить інтегратор; до того сторож каталогу червоний — очікувано.
 */
function sessionInvalidatedText(): string {
  return t('login.sessionInvalidated');
}

/**
 * Вхід: доменний і локальний.
 *
 * ⚠ Обидва способи видають **ту саму cookie** і той самий профіль. Різні
 * механізми сесії для двох способів входу означали б, що половина перевірок
 * безпеки працює лише для однієї половини користувачів.
 */
export function LoginPage(): JSX.Element {
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const sessionInvalidated = searchParams.get(LOGIN_REASON_PARAM) === 'session-invalidated';
  // D-471: вихід після бездіяльності — з межею, якщо адреса її несе (ціле 1–480, інакше текст без числа).
  // ✎ Борг 09.11: після перезавантаження адреса вже без причини (сервер віддав `idleTimeout` лише раз) — тоді
  // причину й межу несе позначка вкладки (`rememberIdleSignOut`). Інша явна причина в адресі її перекриває.
  const reasonParam = searchParams.get(LOGIN_REASON_PARAM);
  const [idleMarker] = useState(() => (reasonParam === null ? readIdleSignOut() : null));
  const idleSignedOut = reasonParam === 'idle' || idleMarker !== null;
  const idleMinutes =
    reasonParam === 'idle' ? Number(searchParams.get(LOGIN_IDLE_MINUTES_PARAM)) : Number(idleMarker?.minutes ?? NaN);
  const idleMinutesKnown = Number.isInteger(idleMinutes) && idleMinutes >= 1 && idleMinutes <= 480;
  const [login, setLogin] = useState('');
  const [password, setPassword] = useState('');
  // ✎ U-9 (аудит 2026-11, UX-16): підказка Caps Lock — лише поки фокус у полі пароля (кілька невдалих спроб блокують
  // обліковий запис, а загальне «невірний логін або пароль» причини не називає).
  const [capsLock, setCapsLock] = useState(false);
  // ⚠ Mantine `PasswordInput` (7.15) не ставить `aria-describedby` на внутрішнє поле для `description` — зв'язок явний.
  const passwordId = useId();
  const trackCapsLock = (event: KeyboardEvent<HTMLInputElement>): void => setCapsLock(event.getModifierState('CapsLock'));
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [lost, setLost] = useState<{ userId: number; edits: LostEdits } | null>(null);
  const [discarding, setDiscarding] = useState(false);
  // PSS-29: ручний повтор завантаження каталогу після «сервер зайнятий».
  const [catalogReloading, setCatalogReloading] = useState(false);

  // Перемальовує сторінку, коли каталог доїхав (інакше видно самі ключі).
  useCatalog();

  // ⚠ Викликається ДО ранніх повернень нижче (завантаження каталогу, збій
  // каталогу): порядок хуків у React має бути однаковий на кожному рендері,
  // і хук після `if (…) return` — це помилка, яка проявляється лише в момент,
  // коли гілка змінюється.
  // A2-06 п.3: 428 на bootstrap — живий сеанс із разовим паролем → одразу на зміну пароля.
  const bootstrap = usePublicBootstrap(() => navigate(routes.changePassword.path, { replace: true }));

  // ✎ `R-16`: лише мови з перекладом (публічний зріз — до входу іншого немає).
  const offeredLanguages = useTranslatedLanguages(bootstrap.languages, 'public');

  // Публічний каталог рядків тягнеться ДО входу: сторінка входу не може
  // показувати ключі замість написів (D-114).
  useEffect(() => {
    // A3: вибір мови на логіні від попереднього відвідування сторінки не переходить у нову сесію.
    markLoginChosenLanguage(null);
    void loadCatalog(preferredLanguage(), 'public');
  }, []);

  // ⚠ Поле зветься `userName`, а не `login`: так називає його
  // `LocalLoginRequest`. До наскрізного аудиту клієнт надсилав `login`, і
  // сервер відповідав 400 «The UserName field is required» — вхід не
  // працював узагалі (`A7-09`).
  async function submit(path: string, body?: unknown): Promise<void> {
    setBusy(true);
    setError(null);

    try {
      await apiFetch(path, {
        method: 'POST',
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });

      // ⛔ AN-108 / S2-05: інші вкладки цього браузера працювали під ПОПЕРЕДНІМ сеансом — вони покидають його
      // (слід незбережених правок їхнього власника, перезавантаження), а не відправляють їх під новим cookie.
      announceSessionChange();
      forgetIdleSignOut();

      // ⚠ Слід втрачених правок читається лише ПІСЛЯ входу і лише свого
      // користувача: до входу невідомо, чий він, а показати його будь-кому
      // означало б розкрити чужу роботу на спільному комп'ютері.
      const found = anyLostEdits() ? await ownLostEdits() : null;
      if (found !== null) {
        setLost(found);
        return;
      }

      // Повернення туди, де людина була, — лише на внутрішній шлях.
      navigate(safeReturnPath(searchParams.get('from')), { replace: true });
    } catch (failure) {
      // ⚠ Текст помилки — від сервера. Невірний пароль і неіснуючий
      // користувач дають ОДНАКОВУ відповідь: різниця між ними — це спосіб
      // перебрати логіни.
      setError(failure);
    } finally {
      setBusy(false);
    }
  }

  // T1-15 (г): вкладка сторінки входу називається системою, а не лишається «ECR Web».
  // Лише коли каталог розв'язано успішно — інакше в заголовок потрапив би `⟦login.title⟧`.
  const titleReady = isCatalogResolved(preferredLanguage(), 'public')
    && !isCatalogFailed(preferredLanguage(), 'public');
  useEffect(() => {
    if (titleReady) document.title = `${t('login.title')} · ECR`;
  });

  // ⛔ Доки каталог не розв'язано, тексту НЕМАЄ. Перший кадр із позначеними
  // ключами (`⟦login.title⟧`) бачив би кожен користувач при кожному відкритті
  // сторінки — а це рівно те, чим була `A7-33`, тільки коротше (`D-138`).
  //
  // ⚠ PSS-29: якщо сервер відповів «зайнято» і каталог чекає повтору — так і кажемо під спінером, щоб людина не
  // тиснула F5 (кожне перезавантаження — ще кілька запитів у ту саму межу).
  const catalogRetrying = isCatalogRetrying(preferredLanguage(), 'public');
  if (
    !isCatalogResolved(preferredLanguage(), 'public') ||
    (catalogRetrying && isCatalogFailed(preferredLanguage(), 'public'))
  ) {
    return (
      <Center h="100vh">
        <Stack align="center" gap="sm">
          <Loader size="sm" />
          {catalogRetrying && (
            <Text size="sm" c="dimmed" role="status">
              {CATALOG_BUSY_RETRYING}
            </Text>
          )}
        </Stack>
      </Center>
    );
  }

  // ⛔ Каталог розв'язано, але невдало: показуємо причину, а не форму з
  // голими ключами (`⟦login.title⟧` тощо) замість написів (`D-138`).
  // Раніше «розв'язано порожнім через збій» і «розв'язано успішно» нічим не
  // різнилися для цієї перевірки, і форма малювалася в обох випадках.
  if (isCatalogFailed(preferredLanguage(), 'public')) {
    const failure = catalogFailure(preferredLanguage(), 'public');

    // ⛔ PSS-29: «сервер зайнятий» — не «перевірте мережу». Людині кажуть правду і дають повторити самій,
    // без перезавантаження сторінки (`ФВ-14.24`: тупикових екранів не буває).
    if (failure?.busy === true) {
      return (
        <Center h="100vh">
          <Card withBorder w={380} p="lg">
            <Stack gap="sm">
              <ErrorAlert error={catalogBusyError(failure.retryAfterSeconds)} />
              <Group justify="flex-end">
                <Button
                  variant="default"
                  loading={catalogReloading}
                  onClick={() => {
                    setCatalogReloading(true);
                    void loadCatalog(preferredLanguage(), 'public').finally(() => setCatalogReloading(false));
                  }}
                >
                  {CATALOG_TRY_AGAIN}
                </Button>
              </Group>
            </Stack>
          </Card>
        </Center>
      );
    }

    return (
      <Center h="100vh">
        <Card withBorder w={380} p="lg">
          <ErrorAlert error={CATALOG_LOAD_FAILED} />
        </Card>
      </Center>
    );
  }

  /*
   * ⛔ Пропозиція, а не некролог (макет `screen-document.js:342`: «Discard» +
   * «Restore N unsaved changes»). Самі правки лежать у сліді й чекають на
   * документі — тут лише вибір: піти по них або стерти слід.
   *
   * ⚠ «Відхилити» стирає слід ОДРАЗУ й лишає людину на вході з формою: це
   * єдина точка, де можна сказати «мені це не потрібно», не відкриваючи
   * документа. Без неї відмовитися від правок можна було б лише пройшовши
   * туди, куди йти не хотілося.
   */
  if (lost !== null) {
    const count = restorableCount(lost.edits);

    return (
      <Center h="100vh">
        <Card withBorder w={380} p="lg">
          <Stack gap="sm">
            <Alert color="statusWarning" role="alert" title={t('login.restoreEdits.title')}>
              {t('login.restoreEdits.text', {
                count,
                documentId: lost.edits.documentId,
              })}
            </Alert>
            <Button onClick={() => navigate(safeReturnPath(lost.edits.from), { replace: true })}>
              {t('login.restoreEdits.continue')}
            </Button>
            {/* ✎ fx-lost-edits-login-discard: nothing is erased by one click: first how many edits and of which document, and that they
                cannot be brought back. */}
            {!discarding && (
              <Button variant="default" onClick={() => setDiscarding(true)}>
                {t('login.restoreEdits.discard')}
              </Button>
            )}
            {discarding && (
              <Stack gap="xs" role="alertdialog" aria-labelledby="login-discard-question" data-testid="login-discard-confirm">
                <Text id="login-discard-question" size="sm">
                  {t('login.restoreEdits.confirm', { count, documentId: lost.edits.documentId })}
                </Text>
                <Button autoFocus variant="default" onClick={() => setDiscarding(false)}>
                  {t('login.restoreEdits.keep')}
                </Button>
            <Button
              color="statusError"
              variant="outline"
              onClick={() => {
                clearLostEdits(lost.userId, lost.edits.documentId);
                setLost(null);
                navigate(safeReturnPath(searchParams.get('from')), { replace: true });
              }}
            >
              {t('login.restoreEdits.confirmDiscard', { count })}
            </Button>
              </Stack>
            )}
          </Stack>
        </Card>
      </Center>
    );
  }

  return (
    <Center h="100vh">
      <Card withBorder w={380} p="lg">
        {/*
         * ⚠ Знак і скорочення — ОЗДОБА, повна назва — заголовок. Порядок саме
         * такий: зчитувач екрана має прочитати назву системи один раз і як
         * заголовок, а не як три уривки тексту (той самий прийом, що в шапці
         * `AppLayout`).
         *
         * ⛔ До цього тут стояв самий лише `Title order={3}` з повною назвою:
         * три слова жирним на всю ширину картки, які переносилися на два
         * рядки і були найгучнішим елементом екрана. Перший екран системи не
         * мав ані знака, ані впізнаваності — лише довгий рядок.
         */}
        <Stack gap="xs" align="center" mb="lg">
          {/* ⚠ Знак і слово мають ОДНАКОВУ пару відтінків. Спершу колір стояв
              один на всю групу — і в темній темі знак лишався темно-синім на
              темному тлі, тоді як слово світлішало. Видно це було лише на
              знімку темної теми, не з коду. */}
          <Group gap="xs" wrap="nowrap">
            <Box c="brand.8" darkHidden>
              <BrandMark size={30} />
            </Box>
            <Box c="brand.2" lightHidden>
              <BrandMark size={30} />
            </Box>
            <Text component="span" fz={30} fw={700} lh={1} c="brand.8" darkHidden>
              ECR
            </Text>
            <Text component="span" fz={30} fw={700} lh={1} c="brand.2" lightHidden>
              ECR
            </Text>
          </Group>

          {/* T1-15 (г): сторінка входу не мала h1/h2 — заголовок тепер `h1` (розмір той самий). */}
          <Title order={1} fz="sm" fw={500} ta="center">
            {t('login.title')}
          </Title>
        </Stack>

        {/*
         * ⛔ Справжня `<form>`, а не набір полів із кнопкою.
         *
         * Тут стояв `<Stack>` із `Button onClick`, і Enter у полі пароля
         * НЕ РОБИВ НІЧОГО: браузер надсилає форму по Enter лише тоді, коли
         * форма є. Рефлекс «набрав пароль — натиснув Enter» є в кожного, і
         * на першому ж екрані системи він упирався в тишу; людині без миші
         * лишалося шукати кнопку табом щоразу (`ФВ-14.16`).
         *
         * ⚠ Знайдено прогоном у справжньому браузері (`A7-49`). Жоден
         * компонентний тест цього не бачить: вони натискають кнопку
         * напряму, тобто перевіряють обробник, а не спосіб до нього
         * дійти.
         */}
        <form
          onSubmit={(event) => {
            event.preventDefault();
            void submit(
              '/api/v1/login/local',
              { userName: login, password } satisfies LocalLoginRequest,
            );
          }}
        >
          <Stack gap="sm">
            {/*
              * Сервер обірвав чинну сесію штампом безпеки (`401 ECR-AUTH-0401`
              * з тілом) — пояснюємо, чому людину повернули. Звичайний «не
              * входив» причини не несе й банера не має.
              */}
            {sessionInvalidated && (
              <Alert color="blue" variant="light" data-login-reason="session-invalidated">
                {sessionInvalidatedText()}
              </Alert>
            )}

            {/* D-471: вихід після бездіяльності — людина має знати, що це не збій і не чужа дія. */}
            {idleSignedOut && (
              <Alert color="blue" variant="light" role="status" data-login-reason="idle">
                {idleMinutesKnown
                  ? t('login.idleSignedOut', { minutes: idleMinutes })
                  : t('login.idleSignedOutNoMinutes')}
              </Alert>
            )}

            {/*
              * ⛔ Кнопка доменного входу малюється лише тоді, коли схема
              * Negotiate СПРАВДІ зареєстрована на сервері
              * (`GET /api/v1/public/bootstrap`). Доти вона стояла завжди, і на
              * майданчику з `Auth:EnableNegotiate=false` єдиним способом
              * дізнатися, що доменний вхід вимкнено, було натиснути її й
              * отримати 401. Кнопка, яка гарантовано відмовляє, гірша за її
              * відсутність: вона виглядає як дефект продукту.
              *
              * ⚠ `type="button"` обов'язковий: усередині форми кнопка без
              * типу — це кнопка НАДСИЛАННЯ, і вхід через Windows
              * перехоплював би Enter замість локального.
              */}
            {bootstrap.windowsSignInEnabled && (
              <Button
                type="button"
                // ⚠ `X-29`: одна заповнена кнопка на екрані. Коли поруч є форма
                // локального входу, основна — її «Sign in» (його запускає
                // Enter), а доменний вхід — поруч, контурною.
                variant={bootstrap.localSignInEnabled ? 'default' : 'filled'}
                onClick={() => void submit('/api/v1/login/windows')}
                loading={busy}
              >
                {t('login.windows')}
              </Button>
            )}

            {bootstrap.windowsSignInEnabled && bootstrap.localSignInEnabled && (
              <Divider label={t('login.or')} labelPosition="center" />
            )}

            {bootstrap.localSignInEnabled && (
              <>
                <TextInput
                  label={t('login.user')}
                  value={login}
                  onChange={(event) => setLogin(event.currentTarget.value)}
                  autoComplete="username"
                />

                <PasswordInput
                  label={t('login.password')}
                  value={password}
                  onChange={(event) => setPassword(event.currentTarget.value)}
                  onKeyDown={trackCapsLock}
                  onKeyUp={trackCapsLock}
                  onBlur={() => setCapsLock(false)}
                  id={passwordId}
                  description={capsLock ? t('login.capsLockOn') : undefined}
                  aria-describedby={capsLock ? `${passwordId}-description` : undefined}
                  autoComplete="current-password"
                  visibilityToggleButtonProps={passwordToggleProps()}
                />

                {/* ⛔ `X-29`: основна дія екрана — заповнена кнопка. Тут стояв
                    `variant="default"`: «Sign in» виглядав сірим, як
                    другорядна дія, хоча саме його запускає Enter у полі. */}
                <Button type="submit" variant="filled" loading={busy}>
                  {t('login.submit')}
                </Button>
              </>
            )}

            <ErrorAlert error={error} />

            <Text size="xs" c="dimmed">
              {t('login.hint')}
            </Text>

            {/*
              * ⛔ Перелік мов — із реєстру сервера, не константа бандла
              * (`ФВ-14.9`): «додавання мови — запис у реєстр, не збірка
              * клієнта». До входу його віддає анонімний `bootstrap`, бо
              * `GET /api/v1/languages` вимагає автентифікації — тобто до цієї
              * дії обіцянка трималася лише ПІСЛЯ входу, а перший екран
              * системи вгадував мову з браузера і не давав її змінити.
              *
              * ⚠ Ховається на одній мові: вибір з одного пункту не є вибором.
              */}
            {offeredLanguages.length > 1 && (
              <NativeSelect
                size="xs"
                variant="unstyled"
                aria-label={LANGUAGE_LABEL}
                value={preferredLanguage()}
                data={offeredLanguages.map((item) => ({
                  value: item.code,
                  label: item.nameNative,
                }))}
                onChange={(event) => {
                  const value = event.currentTarget.value;
                  if (value === preferredLanguage()) return;

                  setLanguage(value);
                  // A3: це ВИБІР людини на логіні — оболонка після входу бере його як мову сесії.
                  markLoginChosenLanguage(value);

                  // ⚠ Область `public`, а не `private`, як у перемикачі
                  // всередині застосунку: приватний зріз анонімний запит не
                  // отримає (ФВ-14.2), і сторінка лишилася б із позначеними
                  // ключами замість написів.
                  void loadCatalog(value, 'public');
                }}
              />
            )}

            {/*
              * ⚠ Версія — рядок вигляду `1.0.0` і тільки: метадані збірки
              * (хеш коміту, гілка) сервер зрізає ДО відповіді, бо цей екран
              * читає кожен, хто дістався порту. Порожнє значення означає «не
              * знаємо» і не малюється зовсім.
              */}
            {bootstrap.productVersion.length > 0 && (
              <Text size="xs" c="dimmed" ta="center">
                {bootstrap.productVersion}
              </Text>
            )}
          </Stack>
        </form>
      </Card>
    </Center>
  );
}
