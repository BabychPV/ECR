import { Suspense, useEffect, useMemo, useState, type JSX } from 'react';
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
import { joinedError } from '@/shared/ui/failedRead';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { showApiError } from '@/shared/ui/notify';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { lazyPart } from '@/shared/ui/lazyPart';

/** How many users per request (X-07): a page, not a list ceiling. */
const UsersPageSize = 200;

/** Without an address there is nowhere to send alerts — the toggle is disabled with a named reason (`D-125`). */
function noEmail(user: UserView): boolean {
  return user.email === null || user.email === '';
}

/** Id of the visible reason next to the disabled toggle — the target of `aria-describedby`. */
function alertsReasonId(userId: number): string {
  return `security-alerts-reason-${userId}`;
}

/**
 * Grants tab — behind `import()`.
 *
 * ⛔ Same reason as on `TemplateVersionPage`: the route stood at 249.3 KB
 * of the 250 ceiling (`D-132`), i.e. it had 0.7 KB of headroom for ALL future edits
 * of shared code. Grants are a separate tab (`tab === 'grants'`), and by
 * default the roles tab opens: code that most visitors
 * never see was paid for by everyone.
 *
 * ⚠ `fallback={null}`: the tab switcher (`SegmentedControl`) stays in
 * place and already shows that the tab changed — the emptiness under it lasts exactly
 * as long as the chunk loads from the same origin. A table skeleton here would
 * be worse: `GrantsPanel` draws its own `AsyncBoundary` with a skeleton, and
 * two skeletons in a row would flicker against each other.
 */
const GrantsPanel = lazyPart(async () => ({
  default: (await import('@/pages/admin/GrantsPanel')).GrantsPanel,
}));

/**
 * ⛔ `UserAccessEditor` carries `<Modal opened={user !== null}>` inside itself,
 * so it is rendered ALWAYS. The gate below (`accessUsed`) is therefore one-way:
 * `editingAccess !== null` would remove the component from the tree at the very moment when the
 * dialog starts closing, and `lazy` would stop being merely a moment of
 * loading — it would spoil the closing animation. Until the "Access" button is
 * pressed, there is nothing in the tree (a closed `Modal` renders no frames anyway);
 * after the first press — exactly what it was before this edit.
 */
const UserAccessEditor = lazyPart(async () => ({
  default: (await import('@/features/security/UserAccessEditor')).UserAccessEditor,
}));

/**
 * "Roles" tab (UI-37: role list, rights in groups, comparison) — behind
 * `import()`. The route sits under the 250 KB ceiling (`D-132`), and a list with groups of
 * rights and its own CSS is +5.8 KB, which would also be paid by whoever came for
 * "Users" or "Grants". While the chunk loads, `AsyncBoundary` has already shown the data, so
 * the pause is a fraction of a second without a skeleton (the same choice as for grants).
 */
const RoleBrowser = lazyPart(async () => ({
  default: (await import('@/features/security/RoleBrowser')).RoleBrowser,
}));

/** "Session" tab (D-471, logout after inactivity) — behind `import()`: route budget, like the other tabs. */
const SessionSettingsPanel = lazyPart(async () => ({
  default: (await import('@/features/security/SessionSettingsPanel')).SessionSettingsPanel,
}));

/** ✎ B155: default approval route — behind `import()`, like the other panels: route budget. */
const ApprovalRouteSection = lazyPart(async () => ({
  default: (await import('@/features/approvalRoutes/ApprovalRouteSection')).ApprovalRouteSection,
}));

/** Roles of catalog groups — behind `import()` for the same reason as grants: route budget. */
const GroupAssignmentsPanel = lazyPart(async () => ({
  default: (await import('@/features/security/GroupAssignmentsPanel')).GroupAssignmentsPanel,
}));

/**
 * Security administration: roles (one role or comparison), grants, users.
 *
 * ⚠ The matrix shows the **declared** rights of roles. The effective rights of a specific
 * user are computed by the server and returned in `/me`: composing them here would be
 * a second implementation of the rules, which sooner or later would show a permission where the server
 * would deny.
 *
 * ⛔ Forms are taken from the generated schema. Before the audit (`A7-05`) the screen declared
 * its own `RoleDto` and `UserDto` with fields `name`, `login`, `isLocal` and `roles` —
 * the server returns none of them, and both tables were drawn empty.
 */
export function SecurityPage(): JSX.Element {
  // ⚠ The tab is also in the URL: "look at this role's grants" without it means
  // "open security and switch to the second tab".
  const [rawTab, setTab] = useUrlState('tab');
  const [, setRoleParam] = useUrlState('role');
  const tab = rawTab ?? 'roles';
  const queryClient = useQueryClient();
  const session = useSession();

  /*
   * ⛔ L9-18: under a "through the user's eyes" simulation the server rejects EVERY non-GET
   * (`SimulationReadOnlyMiddleware`, `ECR-SIM-0403`), while `can()` sees the rights of the TARGET. Without this
   * check the screen showed full edit mode, and every action gave a 403. The same rule as
   * `SheetActions.tsx` (`!me.isSimulation`). Does not affect security — the server guards itself.
   */
  const simulated = session.data?.isSimulation === true;
  const canWrite = (permission: string): boolean => !simulated && can(session.data, permission);

  // ⛔ The page knows only "dialog open/closed". The drafts of "New role" and
  // "New user" live in the dialogs themselves (`CreateRoleModal`, `CreateUserModal`):
  // when they were page state, every character re-rendered the matrix of
  // roles × 41 rights — median 97–120 ms per character on the stand (2026-09-24).
  const [creatingRole, setCreatingRole] = useState(false);
  const [creatingUser, setCreatingUser] = useState(false);

  // Whom we are editing: `null` — dialog closed.
  const [editingAccess, setEditingAccess] = useState<UserView | null>(null);

  // ⚠ "The access dialog has already been opened". Deliberately not reset to `false` —
  // see the comment next to `UserAccessEditor` above.
  const [accessUsed, setAccessUsed] = useState(false);

  // ⛔ WCAG 2.4.3: the dialog is lazy and on first open mounts already open — Mantine then does not
  // know the opener, and Escape left focus on `body` (`SecurityPage.accessFocusReturn.test.tsx`).
  const accessFocus = useOpenerFocusReturn();

  // ⛔ Audit U6: the "Grants" tab, once opened, stays mounted (it is only
  // hidden). The tab lives in the URL (`?tab=`), and `UnsavedGuard` blocks only
  // a PATH change — so switching to "Roles" unmounted `GrantsPanel` and silently
  // lost the unsaved grants draft. A mounted panel keeps both the draft
  // and its registration in `UnsavedGuard` (leaving the page still asks).
  // ⚠ Not reset to `false` — the same pattern as `accessUsed`.
  const [grantsUsed, setGrantsUsed] = useState(tab === 'grants');
  useEffect(() => {
    if (tab === 'grants') setGrantsUsed(true);
  }, [tab]);
  const grantsMounted = grantsUsed || tab === 'grants';

  // ⛔ Alert recipients are DATA, not configuration (`D-125`). A list in environment
  // variables would have to be changed by a deployment every time someone goes on
  // vacation — and that is exactly why it would not be changed.
  const alerts = useMutation({
    mutationFn: (target: { id: number; value: boolean }) =>
      apiFetch(`/api/v1/users/${target.id}/alerts`, {
        method: 'PUT',
        body: JSON.stringify({ receivesAlerts: target.value } satisfies SetAlertsRequest),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
    },
    // ⚠ The reason is shown as is: "no email" is something a person can
    // fix, while "failed" is not.
    onError: showApiError,
  });

  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
  });

  // ⛔ `X-07`: the list was silently truncated at 200 (`?limit=200` and not a word
  // about the rest). The response is cursor-based — pages are loaded with a button under
  // the table, and how many of the total are shown is visible next to it.
  //
  // ⚠ The key is `['users', 'list']`, not `['users']`: under `['users']` lies
  // the regular `UserPage` page (`RegistryConstructorPage`), while here — the
  // pages of an infinite query. Invalidating `['users']` affects both.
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
   * The FULL rights catalog (directive #11, T2) — not the intersection of what is already
   * declared in existing roles.
   *
   * ⛔ Before this request the list was composed as
   * `[...new Set(roles.flatMap(r => r.permissions))]`: a right that no
   * role had yet received did not exist for the role creation form at all —
   * it could be assigned for the first time only by writing directly to the database.
   */
  const permissionCatalog = useQuery({
    queryKey: ['permissions'],
    queryFn: () => apiFetch<PermissionCatalogItem[]>('/api/v1/permissions'),
  });

  // ⚠ `?? []` remains only for "still loading" and stubs with `null`. A FAILURE does not
  // reach here: the matrix sits behind `AsyncBoundary` with `permissionCatalog.error`,
  // the role form — behind `ErrorAlert`. Otherwise a catalog failure drew a matrix without
  // a single rights column, and this read as "roles have no rights".
  // ⚠ `useMemo` — so that `RoleMatrix` (`memo`) gets the same reference until
  // the catalog changes.
  const permissions = useMemo(
    () => [...(permissionCatalog.data ?? [])].sort((a, b) => a.code.localeCompare(b.code)),
    [permissionCatalog.data],
  );

  const retryReferences = (): void => {
    if (roles.error !== null) void roles.refetch();
    if (permissionCatalog.error !== null) void permissionCatalog.refetch();
  };

  // ✎ UI-37: the explanation under the title — its own for each tab (mockup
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
        // C-14: the explanation differs on each tab — the tab strip must not jump).
        reserveDescriptionLines
        actions={
          <Group gap="xs">
            {/* ⚠ The create button belongs to the TAB, not the screen: "create"
                next to role rights and next to the user list
                means different things, and one button for both would be a riddle. */}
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

      {/* ✎ UI-37: tabs — under the header, as in the mockup (`E.Tabs` under
          `PageHeader`), not a switcher in the header's action row. The tab is still in
          the URL (`?tab=`). */}
      <Tabs
        value={tab}
        onChange={(next) => setTab(next === 'roles' ? null : next)}
        keepMounted={false}
      >
        <Tabs.List mb="sm">
          <Tabs.Tab value="roles">{t('security.roles')}</Tabs.Tab>
          <Tabs.Tab value="grants">{t('security.grants')}</Tabs.Tab>
          <Tabs.Tab value="users">{t('security.users')}</Tabs.Tab>
          {/* D-471: session settings — only for those who manage accounts (the server right is the same). */}
          {can(session.data, 'Security.ManageUsers') && (
            <Tabs.Tab value="session">{t('security.session')}</Tabs.Tab>
          )}
        </Tabs.List>

        <Tabs.Panel value="roles">
          <AsyncBoundary<RoleView[]>
            isPending={roles.isPending || permissionCatalog.isPending}
            // ⛔ Role rights are roles × the rights catalog: without the catalog there is only
            // a list of roles with empty groups. So a failure of ANY of the
            // two requests is a failure of the tab, not "draw what arrived".
            error={joinedError(roles, permissionCatalog)}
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

          {/* ✎ B155 (variant C): the site's default route — where neither the template nor the project has its own.
              Read and changed only by `Security.ManageRoles` (the server guards it the same way). */}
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

        {/* ⛔ Roles are needed by ALL tabs (role choice in grants, groups, access),
            while the error boundary above lives only on "Roles". Without this banner a failure
            of `GET /roles` on the other tabs gave empty dropdown lists silently. */}
        {tab !== 'roles' && <ErrorAlert error={roles.error} onRetry={retryReferences} />}

        {/* ⛔ Grants are a separate tab, not a column in role rights. Rights
            answer the question "what a person can do", grants — "to what exactly";
            without the second answer the first opens nothing (`A7-22`).
            ⚠ `keepMounted` only on this panel — see `grantsUsed` above. */}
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
                // ⛔ `X-06`: no `opacity` on the row. Transparency dimmed the row's BUTTONS
                // too — text and action contrast fell below AA, while inactivity is
                // already marked by a badge next to the login.
                <Table.Tr key={user.id} data-inactive={user.isActive ? undefined : ''}>
                  <Table.Td>
                    {user.userName}
                    {/* ⛔ The same defect as in the roles table: `opacity={0.5}`
                        on a row is the only inactivity signal, invisible to a screen reader
                        and unnoticeable on a washed-out screen (UX audit, finding 2/3). */}
                    {!user.isActive && (
                      <Badge ml="xs" size="xs" color="gray" variant="outline">
                        {t('security.inactive')}
                      </Badge>
                    )}
                  </Table.Td>
                  <Table.Td>{user.displayName}</Table.Td>
                  <Table.Td>
                    {/* Local and domain sign-in give the same session; the difference
                        is only in who stores the password. */}
                    <Badge variant="light">{user.provider}</Badge>
                  </Table.Td>
                  <Table.Td>
                    {/* ⛔ Roles and address are edited HERE (`A7-61`, `A7-62`).
                        There was no way to assign a role to an existing user,
                        and the address was not assigned anywhere —
                        the account came out rightless and without notifications. */}
                    <Button
                      size="xs"
                      variant="subtle"
                      disabled={simulated}
                      // G5: in every row — the same "Access"; name with login, like the notification toggle next to it.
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
                    {/* ⛔ Without an email the toggle is DISABLED, not "turns on and
                        silently does not work": an enabled recipient to whom nothing
                        is sent looks configured (`D-125`).
                        ⚠ The reason is visible as TEXT next to it and bound with
                        `aria-describedby`, not a `Tooltip`: a disabled toggle
                        is not focusable and gets no hover in some
                        browsers, so the reason under the mouse was unreachable from the
                        keyboard altogether. */}
                    <Group gap="xs" wrap="nowrap">
                      <Switch
                        size="xs"
                        aria-label={`${t('security.alerts')} · ${user.userName}`}
                        checked={user.receivesAlerts}
                        // ⛔ Audit 2026-09-16 §10.8: here stood a bare
                        // `alerts.isPending` — ONE value of one mutation for
                        // the whole list, so toggling a recipient for one
                        // user disabled the toggles of ALL the rest. Alert recipients
                        // are DATA (`D-125`), and they are changed precisely
                        // as a list: waiting for each request without understanding why the fields
                        // went gray is exactly the behavior from which a list
                        // stops being a list.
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
                      {/* ⚠ One-time password and lockout are visible in the list:
                          "the user cannot sign in" is most often explained
                          by them, not by rights. */}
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

                      {/* ⛔ "View with their rights" (`FV-6.16`). The simulation
                          badge in the header had been drawn since Stage 7, but
                          there was nothing to turn it on with: the system could show
                          a state it could not enter (`A7-39`).

                          ⚠ One cannot simulate oneself — the server will refuse, and
                          the button is deliberately absent here. */}
                      {canWrite('Security.Simulate') &&
                        user.id !== session.data?.userId && (
                          <StartSimulationButton userId={user.id} />
                        )}

                      {/* Lockout and password reset (`BE-12`); the right and "not oneself" — inside. */}
                      <UserAdminActions user={user} />
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    {/* ⛔ `null` — "never signed in", not "data has not
                        arrived yet" (`BE-12`): the default dash of `Timestamp`
                        is overridden by the same catalog key that already carries this
                        value for `CollectionScheduleTab.lastRunAt`. */}
                    <Timestamp value={user.lastSignInAt} fallback={t('sources.never')} />
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>

          {/* ⛔ `X-07`: how many are shown — and an action to see the rest. */}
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
        // LOW: the new role is immediately selected in the list (`?role=` is read by `RoleBrowser`).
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
