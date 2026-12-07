import { Suspense, lazy, useEffect, useMemo, useState, type JSX } from 'react';
import {
  Alert,
  Badge,
  Box,
  Button,
  Group,
  Switch,
  Table,
  Tabs,
  Text,
} from '@mantine/core';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type {
  PermissionCatalogItem,
  RoleView,
  SetAlertsRequest,
  UserPage,
  UserView,
} from '@/api/types';
import { LazyCreateRoleModal, LazyCreateUserModal } from '@/features/security/lazyCreateModals';
import { StartSimulationButton } from '@/features/security/SimulationPanel';
import { UserAdminActions } from '@/features/security/UserAdminActions';
import { useOpenerFocusReturn } from '@/features/projects/useOpenerFocusReturn';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { showApiError } from '@/shared/ui/notify';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';

/** Скільки користувачів за один запит (X-07): сторінка, а не стеля переліку. */
const UsersPageSize = 200;

/** Без адреси алерти нікуди надсилати — перемикач вимкнено з названою причиною (`D-125`). */
function noEmail(user: UserView): boolean {
  return user.email === null || user.email === '';
}

/** Id видимої причини поруч із вимкненим перемикачем — ціль `aria-describedby`. */
function alertsReasonId(userId: number): string {
  return `security-alerts-reason-${userId}`;
}

/**
 * Вкладка грантів — за `import()`.
 *
 * ⛔ Та сама причина, що й на `TemplateVersionPage`: маршрут стояв на 249.3 КБ
 * зі стелі 250 (`D-132`), тобто мав 0.7 КБ запасу на ВСІ майбутні правки
 * спільного коду. Гранти — окрема вкладка (`tab === 'grants'`), і за
 * замовчуванням відкривається вкладка ролей: код, який більшість відвідувачів
 * не показує жодного разу, платився кожним.
 *
 * ⚠ `fallback={null}`: перемикач вкладок (`SegmentedControl`) лишається на
 * місці й уже показує, що вкладка змінилася — порожнеча під ним триває рівно
 * стільки, скільки йде чанк із того самого походження. Скелет таблиці тут був
 * би гіршим: `GrantsPanel` сам малює власний `AsyncBoundary` зі скелетом, і
 * два скелети поспіль блимали б один в одного.
 */
const GrantsPanel = lazy(async () => ({
  default: (await import('@/pages/admin/GrantsPanel')).GrantsPanel,
}));

/**
 * ⛔ `UserAccessEditor` носить `<Modal opened={user !== null}>` усередині себе,
 * тобто рендериться ЗАВЖДИ. Гейт нижче (`accessUsed`) тому односторонній:
 * `editingAccess !== null` знімав би компонент із дерева в ту саму мить, коли
 * діалог починає закриватися, і `lazy` перестав би бути лише моментом
 * завантаження — він зіпсував би анімацію закриття. Доки кнопку «Access» не
 * натиснули, у дереві немає нічого (закрита `Modal` і так не рендерить рамки);
 * після першого натискання — рівно те, що було до цієї правки.
 */
const UserAccessEditor = lazy(async () => ({
  default: (await import('@/features/security/UserAccessEditor')).UserAccessEditor,
}));

/**
 * Вкладка «Ролі» (UI-37: список ролей, права групами, порівняння) — за
 * `import()`. Маршрут стоїть під стелею 250 КБ (`D-132`), а список із групами
 * прав і власним CSS — це +5.8 КБ, які платив би й той, хто прийшов на
 * «Users» чи «Grants». Поки чанк їде, `AsyncBoundary` уже показав дані, тож
 * пауза — частка секунди без скелета (той самий вибір, що й для грантів).
 */
const RoleBrowser = lazy(async () => ({
  default: (await import('@/features/security/RoleBrowser')).RoleBrowser,
}));

/** Вкладка «Session» (D-471, вихід після бездіяльності) — за `import()`: бюджет маршруту, як і решта вкладок. */
const SessionSettingsPanel = lazy(async () => ({
  default: (await import('@/features/security/SessionSettingsPanel')).SessionSettingsPanel,
}));

/** ✎ B155: типовий маршрут погодження — за `import()`, як і решта панелей: бюджет маршруту. */
const ApprovalRouteSection = lazy(async () => ({
  default: (await import('@/features/approvalRoutes/ApprovalRouteSection')).ApprovalRouteSection,
}));

/** Ролі груп каталогу — за `import()` з тієї ж причини, що й гранти: бюджет маршруту. */
const GroupAssignmentsPanel = lazy(async () => ({
  default: (await import('@/features/security/GroupAssignmentsPanel')).GroupAssignmentsPanel,
}));

/**
 * Адміністрування безпеки: ролі (одна роль або порівняння), гранти, користувачі.
 *
 * ⚠ Матриця показує **оголошені** права ролей. Ефективні права конкретного
 * користувача рахує сервер і віддає в `/me`: складати їх тут означало б
 * другу реалізацію правил, яка рано чи пізно покаже дозвіл там, де сервер
 * відмовить.
 *
 * ⛔ Форми беруться зі згенерованої схеми. До аудиту (`A7-05`) екран оголошував
 * власні `RoleDto` і `UserDto` з полями `name`, `login`, `isLocal` і `roles` —
 * жодного з них сервер не віддає, і обидві таблиці малювалися порожніми.
 */
export function SecurityPage(): JSX.Element {
  // ⚠ Вкладка — теж в адресі: «подивись гранти цієї ролі» без неї означає
  // «відкрий безпеку і перемкнись на другу вкладку».
  const [rawTab, setTab] = useUrlState('tab');
  const [, setRoleParam] = useUrlState('role');
  const tab = rawTab ?? 'roles';
  const queryClient = useQueryClient();
  const session = useSession();

  /*
   * ⛔ L9-18: під симуляцією «очима користувача» сервер відхиляє КОЖЕН не-GET
   * (`SimulationReadOnlyMiddleware`, `ECR-SIM-0403`), а `can()` бачить права ЦІЛІ. Без цієї
   * перевірки екран показував повний режим правки, і кожна дія давала 403. Те саме правило, що
   * `SheetActions.tsx` (`!me.isSimulation`). Безпеки не зачіпає — сервер стереже сам.
   */
  const simulated = session.data?.isSimulation === true;
  const canWrite = (permission: string): boolean => !simulated && can(session.data, permission);

  // ⛔ Сторінка знає лише «діалог відкрито/закрито». Чернетки «New role» і
  // «New user» живуть у самих діалогах (`CreateRoleModal`, `CreateUserModal`):
  // коли вони були станом сторінки, кожен символ перерендерював матрицю
  // ролей × 41 право — медіана 97–120 мс на символ на стенді (2026-09-24).
  const [creatingRole, setCreatingRole] = useState(false);
  const [creatingUser, setCreatingUser] = useState(false);

  // Кого редагуємо: `null` — діалог закритий.
  const [editingAccess, setEditingAccess] = useState<UserView | null>(null);

  // ⚠ «Діалог доступу вже відкривали». Назад у `false` не вертається навмисно —
  // див. коментар біля `UserAccessEditor` вище.
  const [accessUsed, setAccessUsed] = useState(false);

  // ⛔ WCAG 2.4.3: діалог лінивий і при першому відкритті монтується вже відкритим — Mantine тоді не
  // знає відкривача, і Escape лишав фокус на `body` (`SecurityPage.accessFocusReturn.test.tsx`).
  const accessFocus = useOpenerFocusReturn();

  // ⛔ Аудит U6: вкладка «Гранти», раз відкрита, лишається змонтованою (лише
  // ховається). Вкладка живе в адресі (`?tab=`), а `UnsavedGuard` блокує лише
  // зміну ШЛЯХУ — тож перехід на «Ролі» розмонтовував `GrantsPanel` і мовчки
  // губив незбережену чернетку грантів. Змонтована панель тримає і чернетку,
  // і свою реєстрацію в `UnsavedGuard` (вихід зі сторінки питає далі).
  // ⚠ Назад у `false` не вертається — той самий взірець, що й `accessUsed`.
  const [grantsUsed, setGrantsUsed] = useState(tab === 'grants');
  useEffect(() => {
    if (tab === 'grants') setGrantsUsed(true);
  }, [tab]);
  const grantsMounted = grantsUsed || tab === 'grants';

  // ⛔ Адресати алертів — ДАНІ, а не конфігурація (`D-125`). Перелік у змінних
  // оточення довелося б міняти розгортанням щоразу, коли хтось іде у
  // відпустку, — і саме тому його б не міняли.
  const alerts = useMutation({
    mutationFn: (target: { id: number; value: boolean }) =>
      apiFetch(`/api/v1/users/${target.id}/alerts`, {
        method: 'PUT',
        body: JSON.stringify({ receivesAlerts: target.value } satisfies SetAlertsRequest),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
    },
    // ⚠ Причина показується як є: «немає пошти» — це те, що людина може
    // виправити, а «не вдалося» — ні.
    onError: showApiError,
  });

  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
  });

  // ⛔ `X-07`: перелік мовчки обрізався на 200 (`?limit=200` і жодного слова
  // про решту). Відповідь курсорна — сторінки довантажуються кнопкою під
  // таблицею, і скільки показано з усіх, видно поруч.
  //
  // ⚠ Ключ `['users', 'list']`, а не `['users']`: під `['users']` лежить
  // звичайна сторінка `UserPage` (`RegistryConstructorPage`), а тут —
  // сторінки нескінченного запиту. Інвалідація `['users']` зачіпає обидва.
  const users = useInfiniteQuery({
    queryKey: ['users', 'list'],
    queryFn: ({ pageParam }: { pageParam: string | null }) =>
      apiFetch<UserPage>(
        `/api/v1/users?limit=${String(UsersPageSize)}`
          + (pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last: UserPage) => last.nextCursor ?? undefined,
    enabled: tab === 'users',
  });

  const usersPage = useMemo<UserPage | undefined>(() => {
    const pages = users.data?.pages;
    if (pages === undefined || pages.length === 0) return undefined;

    return {
      items: pages.flatMap((page) => page.items),
      nextCursor: pages[pages.length - 1]?.nextCursor ?? null,
      totalCount: pages[0]?.totalCount ?? null,
    };
  }, [users.data]);

  /**
   * ПОВНИЙ каталог прав (директива №11, T2) — а не перетин того, що вже
   * оголошено в наявних ролях.
   *
   * ⛔ До цього запиту перелік складався як
   * `[...new Set(roles.flatMap(r => r.permissions))]`: право, якого ще жодна
   * роль не отримала, не існувало для форми створення ролі взагалі —
   * призначити його вперше можна було лише прямим записом у базу.
   */
  const permissionCatalog = useQuery({
    queryKey: ['permissions'],
    queryFn: () => apiFetch<PermissionCatalogItem[]>('/api/v1/permissions'),
  });

  // ⚠ `?? []` лишається лише для «ще їде» й заглушок із `null`. ВІДМОВА сюди
  // не доходить: матриця стоїть за `AsyncBoundary` з `permissionCatalog.error`,
  // форма ролі — за `ErrorAlert`. Інакше відмова каталогу малювала матрицю без
  // жодної колонки прав, і це читалося як «у ролей немає прав».
  // ⚠ `useMemo` — щоб `RoleMatrix` (`memo`) отримував те саме посилання, доки
  // каталог не змінився.
  const permissions = useMemo(
    () => [...(permissionCatalog.data ?? [])].sort((a, b) => a.code.localeCompare(b.code)),
    [permissionCatalog.data],
  );

  const retryReferences = (): void => {
    if (roles.error !== null) void roles.refetch();
    if (permissionCatalog.error !== null) void permissionCatalog.refetch();
  };

  // ✎ UI-37: пояснення під назвою — своє на кожну вкладку (макет
  // `screens-ops.js` `paintHead`: «A role is a set of permissions…» /
  // «Who can reach which…» / «People and service accounts…»).
  const description =
    tab === 'grants'
      ? t('security.subtitle.grants')
      : tab === 'users'
        ? t('security.subtitle.users')
        : tab === 'session'
          ? t('security.subtitle.session')
          : t('security.subtitle.roles');

  return (
    <>
      <PageHeader
        title={t('security.title')}
        description={description}
        // C-14: пояснення різне на кожній вкладці — смуга вкладок не має стрибати.
        reserveDescriptionLines
        actions={
          <Group gap="xs">
            {/* ⚠ Кнопка створення належить ВКЛАДЦІ, а не екрану: «створити»
                поруч із правами ролей і поруч із переліком користувачів
                означає різне, і одна кнопка на обидві була б загадкою. */}
            {tab === 'roles' && canWrite('Security.ManageRoles') && (
              <Button onClick={() => setCreatingRole(true)}>
                {t('security.createRole')}
              </Button>
            )}

            {tab === 'users' && canWrite('Security.ManageUsers') && (
              <Button onClick={() => setCreatingUser(true)}>
                {t('security.createUser')}
              </Button>
            )}
          </Group>
        }
      />

      {simulated && (
        <Alert color="statusWarning" data-testid="security-simulation-read-only" mb="sm">
          {t('deny.SimulationReadOnly')}
        </Alert>
      )}

      {/* ✎ UI-37: вкладки — під шапкою, як у макеті (`E.Tabs` під
          `PageHeader`), а не перемикач у ряду дій шапки. Вкладка й далі в
          адресі (`?tab=`). */}
      <Tabs
        value={tab}
        onChange={(next) => setTab(next === 'roles' ? null : next)}
        keepMounted={false}
      >
        <Tabs.List mb="sm">
          <Tabs.Tab value="roles">{t('security.roles')}</Tabs.Tab>
          <Tabs.Tab value="grants">{t('security.grants')}</Tabs.Tab>
          <Tabs.Tab value="users">{t('security.users')}</Tabs.Tab>
          {/* D-471: налаштування сеансу — лише тим, хто керує обліковими записами (право сервера те саме). */}
          {can(session.data, 'Security.ManageUsers') && (
            <Tabs.Tab value="session">{t('security.session')}</Tabs.Tab>
          )}
        </Tabs.List>

        <Tabs.Panel value="roles">
          <AsyncBoundary<RoleView[]>
            isPending={roles.isPending || permissionCatalog.isPending}
            // ⛔ Права ролі — це ролі × каталог прав: без каталогу є лише
            // перелік ролей із порожніми групами. Тому відмова БУДЬ-ЯКОГО з
            // двох запитів — відмова вкладки, а не «малюємо, що приїхало».
            error={roles.error ?? permissionCatalog.error}
            data={roles.data}
            isEmpty={(all) => all.length === 0}
            emptyTitle={t('security.noRoles')}
            emptyHint={t('security.noRolesHint')}
            skeleton="table"
            onRetry={retryReferences}
          >
            {(all) => (
              <Suspense fallback={null}>
                <RoleBrowser
                  roles={all}
                  permissions={permissions}
                  canManage={canWrite('Security.ManageRoles')}
                />
              </Suspense>
            )}
          </AsyncBoundary>

          {/* ✎ B155 (варіант C): типовий маршрут майданчика — там, де ні шаблон, ні проєкт не мають власного.
              Читає й змінює лише `Security.ManageRoles` (так само стереже сервер). */}
          {can(session.data, 'Security.ManageRoles') && (
            <Box mt="lg">
              <Suspense fallback={null}>
                <ApprovalRouteSection
                  id="default"
                  title={t('approvalRoutes.defaultTitle')}
                  hint={t('approvalRoutes.defaultHint')}
                  scope={{ kind: 'default' }}
                />
              </Suspense>
            </Box>
          )}
        </Tabs.Panel>

        {/* ⛔ Ролі потрібні ВСІМ вкладкам (вибір ролі в грантах, групах, доступі),
            а межа помилки вище живе лише на «Ролях». Без цього банера відмова
            `GET /roles` на інших вкладках давала порожні випадні списки мовчки. */}
        {tab !== 'roles' && <ErrorAlert error={roles.error} onRetry={retryReferences} />}

        {/* ⛔ Гранти — окрема вкладка, а не колонка в правах ролі. Права
            відповідають на питання «що людина вміє», гранти — «до чого саме»;
            без другої відповіді перша не відкриває нічого (`A7-22`).
            ⚠ `keepMounted` лише на цій панелі — див. `grantsUsed` вище. */}
        <Tabs.Panel value="grants" keepMounted>
          {grantsMounted && (
            <div hidden={tab !== 'grants'} data-testid="grants-tab">
              <Suspense fallback={null}>
                <GrantsPanel roles={roles.data ?? []} />
              </Suspense>
            </div>
          )}
        </Tabs.Panel>

        <Tabs.Panel value="session">
          {tab === 'session' && (
            <Suspense fallback={null}>
              <SessionSettingsPanel canManage={canWrite('Security.ManageUsers')} />
            </Suspense>
          )}
        </Tabs.Panel>

        <Tabs.Panel value="users">
      {tab === 'users' && canWrite('Security.ManageUsers') && (
        <Suspense fallback={null}>
          <GroupAssignmentsPanel roles={roles.data ?? []} />
        </Suspense>
      )}

      {tab === 'users' && (
        <AsyncBoundary<UserPage>
          isPending={users.isPending}
          error={users.error}
          data={usersPage}
          isEmpty={(page) => page.items.length === 0}
          emptyTitle={t('security.noUsers')}
          emptyHint={t('security.noUsersHint')}
          skeleton="table"
          onRetry={() => void users.refetch()}
        >
          {(page) => (
          <>
          <Table striped className="ecr-sticky-head">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('security.login')}</Table.Th>
                <Table.Th>{t('security.name')}</Table.Th>
                <Table.Th>{t('security.kind')}</Table.Th>
                <Table.Th>{t('security.access')}</Table.Th>
                <Table.Th>{t('security.alerts')}</Table.Th>
                <Table.Th>{t('security.userState')}</Table.Th>
                <Table.Th>{t('security.lastSignIn')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {page.items.map((user) => (
                // ⛔ `X-06`: без `opacity` на рядку. Прозорість гасила й КНОПКИ
                // рядка — контраст тексту й дій падав нижче AA, а неактивність і
                // так позначена бейджем поруч із логіном.
                <Table.Tr key={user.id} data-inactive={user.isActive ? undefined : ''}>
                  <Table.Td>
                    {user.userName}
                    {/* ⛔ Той самий дефект, що й у таблиці ролей: `opacity={0.5}`
                        на рядку — єдиний сигнал неактивності, невидимий читалці
                        й непомітний на бляклому екрані (UX-аудит, знахідка 2/3). */}
                    {!user.isActive && (
                      <Badge ml="xs" size="xs" color="gray" variant="outline">
                        {t('security.inactive')}
                      </Badge>
                    )}
                  </Table.Td>
                  <Table.Td>{user.displayName}</Table.Td>
                  <Table.Td>
                    {/* Локальний і доменний вхід дають ту саму сесію; різниця
                        лише в тому, хто зберігає пароль. */}
                    <Badge variant="light">{user.provider}</Badge>
                  </Table.Td>
                  <Table.Td>
                    {/* ⛔ Ролі й адреса правляться ТУТ (`A7-61`, `A7-62`).
                        Способу призначити роль наявному користувачеві не
                        існувало взагалі, а адреса не присвоювалася ніде —
                        обліковий запис виходив безправним і без сповіщень. */}
                    <Button
                      size="xs"
                      variant="subtle"
                      disabled={simulated}
                      // G5: у кожному рядку — та сама «Access»; ім'я з логіном, як у перемикача сповіщень поруч.
                      aria-label={`${t('security.access')} · ${user.userName}`}
                      onClick={() => {
                        accessFocus.remember();
                        setAccessUsed(true);
                        setEditingAccess(user);
                      }}
                    >
                      {t('security.access')}
                    </Button>
                  </Table.Td>
                  <Table.Td>
                    {/* ⛔ Без пошти перемикач ВИМКНЕНИЙ, а не «вмикається і
                        мовчки не працює»: увімкнений адресат, якому нічого не
                        надсилається, виглядає як налаштований (`D-125`).
                        ⚠ Причину видно ТЕКСТОМ поруч і прив'язано
                        `aria-describedby`, а не `Tooltip`: вимкнений перемикач
                        не фокусується і не отримує наведення в частині
                        браузерів, тож причина під мишею була недосяжна з
                        клавіатури взагалі. */}
                    <Group gap="xs" wrap="nowrap">
                      <Switch
                        size="xs"
                        aria-label={`${t('security.alerts')} · ${user.userName}`}
                        checked={user.receivesAlerts}
                        // ⛔ Аудит 2026-09-16 §10.8: тут стояло голе
                        // `alerts.isPending` — ОДНЕ значення однієї мутації на
                        // весь перелік, тож перемикання адресата для одного
                        // користувача гасило перемикачі ВСІХ решти. Адресати
                        // алертів — це ДАНІ (`D-125`), і їх міняють саме
                        // списком: чекати кожен запит, не розуміючи, чому поля
                        // погасли, — рівно та поведінка, від якої список
                        // перестає бути списком.
                        disabled={
                          simulated ||
                          noEmail(user) ||
                          (alerts.isPending && alerts.variables?.id === user.id)
                        }
                        aria-describedby={noEmail(user) ? alertsReasonId(user.id) : undefined}
                        onChange={(event) =>
                          alerts.mutate({ id: user.id, value: event.currentTarget.checked })
                        }
                      />
                      {noEmail(user) && (
                        <Text id={alertsReasonId(user.id)} size="xs" c="dimmed" maw={220}>
                          {t('security.alertsNeedEmail')}
                        </Text>
                      )}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    <Group gap="xs">
                      {/* ⚠ Разовий пароль і блокування видно в переліку:
                          «користувач не може увійти» найчастіше пояснюється
                          саме ними, а не правами. */}
                      {user.mustChangePassword && (
                        <Badge size="sm" color="statusWarning" variant="light">
                          {t('security.mustChangePassword')}
                        </Badge>
                      )}
                      {user.isLockedOut && (
                        <Badge size="sm" color="statusError" variant="light">
                          {t('security.lockedOut')}
                        </Badge>
                      )}
                      {user.isBootstrapAdmin && (
                        <Badge size="sm" variant="outline">
                          {t('security.bootstrap')}
                        </Badge>
                      )}

                      {/* ⛔ «Подивитися його правами» (`ФВ-6.16`). Бадж
                          симуляції в шапці малювався від Етапу 7, а
                          ввімкнути її не було чим: система вміла показати
                          стан, у який не могла увійти (`A7-39`).

                          ⚠ Себе симулювати не можна — сервер відмовить, і
                          кнопки тут немає навмисно. */}
                      {canWrite('Security.Simulate') &&
                        user.id !== session.data?.userId && (
                          <StartSimulationButton userId={user.id} />
                        )}

                      {/* Блокування й скидання пароля (`BE-12`); право і «не себе» — всередині. */}
                      <UserAdminActions user={user} />
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    {/* ⛔ `null` — «жодного разу не входив», а не «дані ще не
                        приїхали» (`BE-12`): дефолтне тире `Timestamp`
                        перекрито тим самим ключем каталогу, що вже несе це
                        значення для `CollectionScheduleTab.lastRunAt`. */}
                    <Timestamp value={user.lastSignInAt} fallback={t('sources.never')} />
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>

          {/* ⛔ `X-07`: скільки показано — і дія, щоб побачити решту. */}
          {page.nextCursor !== null && (
            <Group gap="sm" mt="md" data-users-more="">
              <Text size="sm" c="dimmed">
                {page.totalCount === null || page.totalCount === undefined
                  ? t('common.shownSoFar', { shown: page.items.length })
                  : t('common.shownOf', { shown: page.items.length, total: page.totalCount })}
              </Text>
              <Button
                variant="default"
                loading={users.isFetchingNextPage}
                onClick={() => void users.fetchNextPage()}
              >
                {t('documents.more')}
              </Button>
            </Group>
          )}
          </>
          )}
        </AsyncBoundary>
      )}
        </Tabs.Panel>
      </Tabs>

      <LazyCreateRoleModal
        opened={creatingRole}
        onClose={() => setCreatingRole(false)}
        permissions={permissions}
        permissionCatalogError={permissionCatalog.error}
        onRetry={retryReferences}
        // LOW: нова роль одразу обрана в списку (`?role=` читає `RoleBrowser`).
        onCreated={(code) => setRoleParam(code)}
      />

      {accessUsed && (
        <Suspense fallback={null}>
          <UserAccessEditor
            user={editingAccess}
            roles={roles.data ?? []}
            onClose={() => {
              setEditingAccess(null);
              accessFocus.restore();
            }}
          />
        </Suspense>
      )}

      <LazyCreateUserModal
        opened={creatingUser}
        onClose={() => setCreatingUser(false)}
        roles={roles.data ?? []}
        rolesError={roles.error}
        onRetry={retryReferences}
      />
    </>
  );
}
