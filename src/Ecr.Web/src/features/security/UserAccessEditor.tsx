import { Suspense, useEffect, useRef, useState, type JSX } from 'react';
import { Button, Combobox, Group, MultiSelect, Stack, Text, TextInput } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { AffectedRolesResponse, RoleScopeDto, RoleView, UserView } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { FormModal } from '@/shared/ui/FormModal';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { logSuppressedDetail, problemText } from '@/shared/ui/problemText';
import { t } from '@/shared/i18n';
import {
  RoleDateFields,
  RoleScopeFields,
  datesValid,
  scopesToSend,
  scopesValid,
  useUserRoleScopes,
  validityToSend,
  type DatesDraft,
  type ScopeDraft,
} from './UserRoleScopes';
import { isAdministratorRole, isDocumentRole } from './roleScope';
import { scopeProblem } from './roleScope';
import { DatedRoleNotices } from './DatedRoleNotices';
import { roleLabel } from './roleLabel';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⛔ Do not remove as an "unused export" (D-132, measured 2026-10-24). Rollup places a module in a shared chunk by the SET of
 * entries that pull it in. This lazy chunk is the only entry that takes the `Combobox` core (via `MultiSelect`) without `Select`, and
 * because of it the core moved out of the `Select` chunk into a separate `OptionsDropdown-*.js`: +0.4…0.5 KB gzip of per-file cost on ~25
 * routes with `Select`. Rollup keeps the export of a lazy entry, so `Select` is now in this chunk's graph, the entry sets
 * of the core and `Select` match, and the core lands in the `Select` chunk (−0.5 KB on those routes, none heavier). The cost is that the
 * `Select` chunk (~1.4 KB) is loaded together with this dialog. `manualChunks` is worse here — see `vite.config.ts`.
 * Check: after `npm run build` there is no `OptionsDropdown-*.js` in `dist/assets`.
 */
export { Select as SelectChunkAnchor } from '@mantine/core';

// ⚠ The effective-access breakdown (FR-6.16) is a separate chunk: it is not visible in the dialog until the administrator
// presses the button, so the security page does not pay a single byte for it.
const EffectiveAccessPanel = lazyPart(async () => ({
  default: (await import('./EffectiveAccessPanel')).EffectiveAccessPanel,
}));

/** Key `409`: replacing roles would leave the system without an active administrator (`ReplaceUserRolesHandler`). */
const LastAdministratorKey = 'err.ECR-SEC-0409.lastAdministrator';

/** Key `409`: someone else has just changed this role assignment (`UQ_RoleAssignment_User`, P1 08.11). */
const RoleAssignmentConflictKey = 'err.ECR-SEC-0409.roleAssignmentConflict';

/**
 * Roles and email of an existing user.
 *
 * ⛔ There were two defects here, and both were silent.
 *
 * `A7-61`: there was no way at all to assign a role to an existing
 * user. Roles were granted only at creation, and the creation form
 * sent an empty list — the account came out looking functional
 * but actually without rights, and there was nothing to fix it with.
 *
 * `A7-62`: `User.Email` was assigned nowhere in the system. `NotificationJob`
 * always received an empty recipient list, so notifications (`FR-12`)
 * reached nobody, and the alert toggle was permanently inactive and looked
 * like a setting that had simply been turned off.
 */
export function UserAccessEditor({
  user,
  roles,
  onClose,
}: {
  user: UserView | null;
  roles: RoleView[];
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [selected, setSelected] = useState<string[]>([]);
  const [email, setEmail] = useState('');

  // ⛔ UI audit, lane 1 (`lane1-roles-dropdown-traps-clicks.md`): `Escape`,
  // a click on the multiselect's own chevron and a click elsewhere in the dialog did not
  // close the role options list — it stayed open OVER Save/Cancel and
  // intercepted clicks meant for them. There is more than one cause: (1) the stock
  // `MultiSelect.onClick` for `searchable` ALWAYS calls `openDropdown()`
  // (never `toggleDropdown()`), so a click on its own toggle could not
  // close it; (2) `Modal`'s Escape is a window-level capture listener
  // (`use-modal.cjs`) that fires BEFORE any React handler
  // on a nested field, so relying on the dropdown to "catch up" and
  // stop it on its own is fragile. Solution: we control the dropdown state OURSELVES
  // (`dropdownOpened`/`onDropdownOpen`/`onDropdownClose`), turn off
  // `Modal.closeOnEscape` while it is open, and our own capture handler
  // on `Escape`/click intercepts both cases BEFORE they reach
  // Save/Cancel or `Modal`. A click INSIDE the dropdown itself (the real
  // options marked `role="listbox"`/`role="option"` — the standard ARIA
  // pattern of Mantine `Combobox`, not an implementation detail that could change
  // unnoticed) is left alone: Mantine keeps selecting the option itself.
  const [rolesOpened, setRolesOpened] = useState(false);
  const [showEffective, setShowEffective] = useState(false);
  const rolesFieldRef = useRef<HTMLDivElement>(null);

  // ⛔ UI audit, lane 1: the selected list COULD be non-empty and at the same time
  // grant no right at all — a role without rights is not seen by `AsyncBoundary`'s "no roles"
  // (below) at all, because from the multiselect's point of view the role is ASSIGNED.
  // An admin who removed the only meaningful role and added an empty one in its place
  // got no hint as to why the account still sees nothing.
  const grantsNothing =
    selected.length > 0 &&
    selected.every((code) => {
      const role = roles.find((r) => r.code === code);
      return role !== undefined && role.permissions.length === 0 && role.dangerousPermissions.length === 0;
    });

  const assigned = useQuery({
    queryKey: ['user-roles', user?.id],
    queryFn: () => apiFetch<string[]>(`/api/v1/users/${user?.id ?? 0}/roles`),
    enabled: user !== null,
  });

  // ⚠ The form is filled with what is ALREADY assigned. An empty list on
  // opening would look like "no roles", and saving would silently take away
  // all rights.
  useEffect(() => {
    if (assigned.data !== undefined) {
      setSelected(assigned.data);
      setDatesDraft({});
    }
  }, [assigned.data]);

  useEffect(() => {
    setEmail(user?.email ?? '');
  }, [user]);

  // FR-6.14: role scopes — a draft on top of the saved ones.
  const scopes = useUserRoleScopes(user?.id ?? null);
  const [scopeDraft, setScopeDraft] = useState<ScopeDraft>({});
  // ✎ P-1201-DEPUTY (AC-7): validity period of the selected roles; saved open-ended ones have no dates.
  const [datesDraft, setDatesDraft] = useState<DatesDraft>({});
  const [scopeError, setScopeError] = useState<{ code: string; text: string } | null>(null);
  // `409 lastAdministrator` (protection of the last administrator when replacing roles): the text is also under
  // the roles field, not only in a toast that disappears; the field gets `aria-invalid` and an error description.
  const [rolesError, setRolesError] = useState<string | null>(null);
  const baselineKey = JSON.stringify(scopes.baseline);

  useEffect(() => {
    setScopeDraft(JSON.parse(baselineKey) as ScopeDraft);
  }, [baselineKey]);

  /**
   * Saving roles and email are TWO independent writes, and the second may fail
   * after the first.
   *
   * ⛔ Audit 2026-09-16 §10.8: a partial failure was neither named nor refreshed the
   * cache. `onSuccess` does not run when `mutationFn` threw, so on a failure of
   * `PUT …/email` (and it is real: the address may already belong to another
   * account) the `['users']`/`['user-roles', id]` cache stayed with the OLD roles,
   * although the server had already applied the new ones — and the admin saw only text about the email.
   * The costliest consequence is a retry: they "fixed" what was already saved,
   * looking at a stale list, and `PUT …/roles` here is a FULL replacement.
   *
   * ⚠ Therefore: (1) invalidation lives in `onSettled` — it is about the fact that something
   * CHANGED on the server, not about whether everything succeeded; (2) the partial-failure message
   * names both facts — what was saved and what was not — and does so
   * with existing catalog strings (a new string lives in the DB seed, outside this package);
   * (3) the dialog is NOT closed, because closing it would hide what
   * remained unsaved.
   */
  const save = useMutation({
    onMutate: () => setRolesError(null),
    mutationFn: async () => {
      const scopesBody: Record<string, RoleScopeDto> | undefined = scopesToSend(
        selected,
        scopeDraft,
        scopes.baseline,
        scopes.state,
      );
      const validity = validityToSend(selected, datesDraft);
      const result = await apiFetch<AffectedRolesResponse>(
        `/api/v1/users/${user?.id ?? 0}/roles`,
        {
          method: 'PUT',
          body: JSON.stringify({
            roleCodes: selected,
            ...(validity !== undefined && { validity }),
            ...(scopesBody !== undefined && { scopes: scopesBody }),
          }),
        },
      );

      try {
        await apiFetch(`/api/v1/users/${user?.id ?? 0}/email`, {
          method: 'PUT',
          body: JSON.stringify({ email: email.trim().length === 0 ? null : email.trim() }),
        });
      } catch (error) {
        throw new PartialAccessSaveError(result.roles, error);
      }

      return result;
    },

    // ⚠ The cache is re-read in BOTH cases: the roles have already been changed on the server even
    // when the second write failed.
    onSettled: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
      await queryClient.invalidateQueries({ queryKey: ['user-roles', user?.id] });
      await queryClient.invalidateQueries({ queryKey: ['user-role-assignments', user?.id] });
    },
    onSuccess: (result) => {
      onClose();
      showDone(t('security.accessSaved', { count: result.roles }));
    },
    onError: (error) => {
      if (error instanceof PartialAccessSaveError) {
        // ⚠ `statusWarning`, not `statusError`: part of the work is DONE, and
        // a red "failed" here would read as "nothing happened".
        notifications.show({
          color: 'statusWarning',
          message: `${t('security.accessSaved', { count: error.savedRoles })} · ${messageOf(error.cause)}`,
          closeButtonProps: notificationCloseButtonProps,
        });

        return;
      }

      if (
        error instanceof EcrApiError &&
        error.problem.status === 409 &&
        (error.problem.extensions2?.['messageKey'] === LastAdministratorKey ||
          error.problem.extensions2?.['messageKey'] === RoleAssignmentConflictKey)
      ) {
        setRolesError(messageOf(error));
      }

      // FR-6.14: `403 noProjectManageGrant` / `422` about the scope — also next to
      // that role's field, so it is visible WHICH scope was rejected.
      const problem = scopeProblem(error);
      if (problem !== null) {
        const code =
          problem.roleCode ??
          selected.find(
            (c) => problem.projectId !== null && (scopeDraft[c]?.projects ?? []).includes(problem.projectId),
          );
        if (code !== undefined) setScopeError({ code, text: messageOf(error) });
      }

      showApiError(error);
    },
  });

  return (
    <FormModal
      opened={user !== null}
      onClose={onClose}
      title={`${t('security.access')} · ${user?.userName ?? ''}`}
      // ⛔ lane 1: while the roles list is open, `Escape` must close ONLY
      // it — not the whole dialog (`Modal`'s own Escape would otherwise fire
      // before the capture handler below, see the comment above).
      closeOnEscape={!rolesOpened}
      // fx-security-ux AC-0: the row’s three fields (sheets, period from/to) fit on one line only in a wide dialog.
      size="lg"
    >
      {/* ⛔ lane 1: capture handlers on the WRAPPER — to see the click/Escape
          BEFORE Save/Cancel and `MultiSelect` itself. A click inside the roles
          field or in the dropdown itself (the real options, `role="listbox"`)
          passes through unchanged; any other click while the list is
          open only closes it and does NOT reach Save/Cancel — this is
          the fix for "a click on Save while the list is open must not select
          a role": without a second click the list no longer gets in the way. */}
      <div
        onClickCapture={(event) => {
          if (!rolesOpened) {
            return;
          }
          const target = event.target instanceof Element ? event.target : null;
          const insideDropdown = target?.closest('[role="listbox"]') != null;
          const insideField = rolesFieldRef.current?.contains(target) ?? false;
          if (insideDropdown || insideField) {
            return;
          }
          event.preventDefault();
          event.stopPropagation();
          setRolesOpened(false);
        }}
        onKeyDownCapture={(event) => {
          if (rolesOpened && event.key === 'Escape') {
            event.stopPropagation();
            setRolesOpened(false);
          }
        }}
      >
      {/*
       * ⛔ A failed roles request and a genuinely empty list used to look
       * THE SAME: both drew the same yellow "no roles" warning, and
       * the cause of the failure could not be seen anywhere (`Q-254`). `AsyncBoundary`
       * draws the error (`ErrorAlert`, `role="alert"`) separately from the empty
       * state — the same defect class as `A7-04`.
       *
       * ⛔ ATTENTION (UI audit, lane 1): there is DELIBERATELY no `isEmpty` here —
       * without it `AsyncBoundary` never replaces the children with an empty state.
       * Previously `isEmpty={() => selected.length === 0}` checked the LIVE state
       * of the form, not the server response: as soon as the admin removed the last role chip
       * in `MultiSelect`, `AsyncBoundary` instantly hid the `MultiSelect` ITSELF and
       * drew non-editable text instead — without any control
       * to add a role back. The only way out was "Cancel", which discarded both this
       * change and any other made in the same session (for example,
       * an email edit). The warning below (`security.noRolesTitle`/
       * `security.noRolesWarning`) stays — with the same text — but
       * ALONGSIDE the control, not INSTEAD of it (the same pattern as the already
       * working "Add grant" in `GrantsPanel.tsx`: the button sits OUTSIDE
       * `AsyncBoundary`, so an empty grants list likewise does not hide
       * the way to add the first one).
       */}
      <AsyncBoundary<string[]>
        isPending={user !== null && assigned.isPending}
        error={assigned.error}
        data={user === null ? undefined : assigned.data}
        skeleton="form"
        onRetry={() => void assigned.refetch()}
      >
        {() => (
          <>
            <div ref={rolesFieldRef}>
              <MultiSelect
                mt="md"
                label={t('security.roles')}
                description={t('security.rolesHint')}
                data={roles.map((r) => ({ value: r.code, label: roleLabel(r) || r.code }))}
                value={selected}
                error={rolesError}
                onChange={(value) => {
                  setRolesError(null);
                  setSelected(value);
                }}
                searchable
                dropdownOpened={rolesOpened}
                onDropdownOpen={() => setRolesOpened(true)}
                onDropdownClose={() => setRolesOpened(false)}
                rightSectionPointerEvents="all"
                rightSection={
                  <Combobox.Chevron
                    size="sm"
                    style={{ cursor: 'pointer' }}
                    data-testid="roles-dropdown-toggle"
                    // ⛔ lane 1: the stock `rightSection` chevron does not react
                    // to a click at all (`rightSectionPointerEvents` defaults
                    // to "none" when `clearable` is off) — so
                    // "a click on its own chevron" used to do NOTHING.
                    // `stopPropagation` here keeps the click from reaching the
                    // `PillsInput` wrapper, whose own `onClick` for
                    // `searchable` ALWAYS opens (never closes).
                    onMouseDown={(event) => event.preventDefault()}
                    onClick={(event) => {
                      event.stopPropagation();
                      setRolesOpened((opened) => !opened);
                    }}
                  />
                }
              />
            </div>

            {/* ⛔ P1 08.11: an expired role surfaced — not "missing", but "expired <date>, re-assign?". */}
            <DatedRoleNotices
              userId={user?.id ?? null}
              selected={selected}
              label={(code) => roleLabel(roles.find((r) => r.code === code)) || code}
              onReassign={(code) => {
                setRolesError(null);
                setSelected((current) => (current.includes(code) ? current : [...current, code]));
              }}
              onChangeDates={(row) => {
                setRolesError(null);
                setSelected((current) => (current.includes(row.roleCode) ? current : [...current, row.roleCode]));
                setDatesDraft((draft) => ({
                  ...draft,
                  [row.roleCode]: { from: row.validFrom?.slice(0, 10) ?? null, to: row.validTo?.slice(0, 10) ?? null },
                }));
              }}
            />

            {/*
             * ⛔ NOT `<Alert>`: Mantine gives it `role="alert"` by
             * default, and that is exactly the state from which `Q-254` deliberately
             * distinguished "really empty" (`AsyncBoundary.tsx`'s own
             * comment about `NoPermissionState`/`EmptyState` — both
             * DELIBERATELY without `role="alert"`, so that the error code with correlation
             * (`ErrorAlert`) remains the only thing a screen reader user hears as an
             * alarm).
             */}
            {selected.length === 0 && (
              <Stack gap="xs" mt="xs">
                <Text size="sm" fw={600} c="statusWarning">
                  {t('security.noRolesTitle')}
                </Text>
                <Text size="sm" c="dimmed">
                  {t('security.noRolesWarning')}
                </Text>
              </Stack>
            )}

            {/* ⛔ UI audit, lane 1: the role(s) are assigned, but none carries
                any right — the same trap as "no roles", only
                invisible to the multiselect itself. */}
            {grantsNothing && (
              <Stack gap="xs" mt="xs">
                <Text size="sm" fw={600} c="statusWarning">
                  {t('security.rolesGrantNothingTitle')}
                </Text>
                <Text size="sm" c="dimmed">
                  {t('security.rolesGrantNothingWarning')}
                </Text>
              </Stack>
            )}

            <RoleDateFields
              selected={selected}
              roleName={(code) => roleLabel(roles.find((r) => r.code === code)) || code}
              draft={datesDraft}
              onChange={(code, dates) => setDatesDraft((draft) => ({ ...draft, [code]: dates }))}
            />
            <RoleScopeFields
              selected={selected}
              roleName={(code) => roleLabel(roles.find((r) => r.code === code)) || code}
              documentRole={(code) => isDocumentRole(roles.find((r) => r.code === code))}
              administratorRole={(code) => isAdministratorRole(roles.find((r) => r.code === code))}
              draft={scopeDraft}
              state={scopes.state}
              error={scopeError}
              onChange={(code, scope) => {
                setScopeError(null);
                setScopeDraft((draft) => ({ ...draft, [code]: scope }));
              }}
            />
          </>
        )}
      </AsyncBoundary>

      <TextInput
        mt="sm"
        label={t('security.email')}
        description={user?.emailFromDirectory === true ? t('security.emailFromDirectory') : t('security.emailHint')}
        value={email}
        onChange={(event) => setEmail(event.currentTarget.value)}
      />

      {user !== null && (
        <Button mt="sm" variant="subtle" size="xs" onClick={() => setShowEffective((shown) => !shown)}>
          {showEffective ? t('effectiveAccess.hide') : t('effectiveAccess.show')}
        </Button>
      )}
      {user !== null && showEffective && (
        <Suspense fallback={null}>
          <EffectiveAccessPanel userId={user.id} />
        </Suspense>
      )}

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        {/* ⛔ Blocked until `assigned` has confirmed precisely the current roles
            of the user: PUT here is a full replacement (`roleCodes: []` removes
            ALL roles), and a failed request leaves `selected` empty — without
            this, saving would silently take away all rights after an ordinary
            network failure. */}
        <Button
          loading={save.isPending}
          // D-214: a period boundary that is not a period — the field already says so;
          // sending it would be pointless (the server would answer 422).
          disabled={assigned.isPending || Boolean(assigned.error) || !scopesValid(selected, scopeDraft) || !datesValid(selected, datesDraft)}
          onClick={() => save.mutate()}
        >
          {t('common.save')}
        </Button>
      </Group>
      </div>
    </FormModal>
  );
}

/**
 * Roles saved, address not (audit §10.8).
 *
 * ⛔ A separate type, not a flag in the message: the failure handler must
 * DISTINGUISH "nothing happened" (the first write failed) from "half applied"
 * — both the colour and whether to close the dialog depend on this. Distinguishing by
 * text would mean comparing catalog strings.
 */
class PartialAccessSaveError extends Error {
  /** How many roles the server actually applied before the second write failed. */
  readonly savedRoles: number;

  /** Failure of the SECOND write — its text is what we show the person. */
  override readonly cause: unknown;

  constructor(savedRoles: number, cause: unknown) {
    super('partial access save');
    this.name = 'PartialAccessSaveError';
    this.savedRoles = savedRoles;
    this.cause = cause;
  }
}

/**
 * The failure text — by the same parsing as `showApiError` (`problemText`).
 *
 * ⛔ `X-08`: here stood `error.message` (`detail ?? title` without language parsing) —
 * the server's raw `detail` in Ukrainian or `TypeError: …` for the network. Now:
 * a localized detail, and without it — the catalog problem title.
 */
function messageOf(error: unknown): string {
  const shown = problemText(error);

  logSuppressedDetail(shown);

  return shown.detail ?? shown.title;
}
