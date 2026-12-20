import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Menu, Modal, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError, apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { RoleIdResponse, RoleView } from '@/api/types';
import { showApiError, showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { t } from '@/shared/i18n';

// ⚠ Straight from the schema: `api/types.ts` is a shared file outside the scope of this subtask.
type RenameRoleRequest = components['schemas']['RenameRoleRequest'];

/** The role is not deleted: assignments, grants, route steps or access rules rely on it. */
const ROLE_CONFLICT = 'ECR-SEC-0409';

/** What relies on the role, if the refusal is about exactly that. */
interface RoleUsage {
  assignments: number;
  grants: number;
  /** Approval route steps with this role (V-09). */
  approvalSteps: number;
  /** Period access rules bound to the role. */
  periodAccessRules: number;
}

/**
 * Counters from a role-deletion refusal (directive No. 15, `BE-14`).
 *
 * ⛔ `null`, not zeros, when the refusal is a different one: `ECR-SEC-0409` is also "the role
 * is built-in" and "the code is taken", and there are no counters there. Zeros would assert
 * a fact the server did not state.
 *
 * ⚠ The server writes the numbers in extensions as strings — hence `Number(...)`.
 */
function roleUsage(error: unknown): RoleUsage | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== ROLE_CONFLICT) return null;

  const assignments = Number(error.problem.extensions2?.['assignments']);
  const grants = Number(error.problem.extensions2?.['grants']);

  if (!Number.isFinite(assignments) || !Number.isFinite(grants)) return null;

  // ⚠ Two new counters (V-09) — zero if the server did not name them: the refusal
  // "the role is in use" without them stays the same refusal, not a different one.
  const count = (key: string): number => {
    const value = Number(error.problem.extensions2?.[key]);
    return Number.isFinite(value) ? value : 0;
  };

  return {
    assignments,
    grants,
    approvalSteps: count('approvalSteps'),
    periodAccessRules: count('periodAccessRules'),
  };
}

type Action = 'clone' | 'rename' | 'delete';

/**
 * Actions on a role in a permissions matrix row: clone, rename, delete.
 *
 * ⚠ A built-in role gets only "clone": the server would refuse the rest
 * (`409`), and a button that always ends in a refusal is a puzzle, not an action.
 */
/**
 * ✎ UI-37: `placement="header"` — the same actions in the header of the selected role
 * (master-detail, mockup `screens-ops.js` `paintDetail`): a built-in role has
 * one "Clone as custom role" button, a custom one has a "More" menu (Rename / Clone /
 * Delete). The dialogs and requests are the same, only the button that opens them changes.
 */
export function RoleActions({
  role,
  placement = 'row',
}: {
  role: RoleView;
  placement?: 'row' | 'header';
}): JSX.Element {
  const queryClient = useQueryClient();
  const [action, setAction] = useState<Action | null>(null);
  const [code, setCode] = useState('');

  /*
   * ⛔ B145: the role for which the delete dialog is open is fixed at the moment of opening, not `role` at the
   * moment of the click. After deletion the list is re-read, and the panel shows a DIFFERENT role: the component is not
   * remounted, it just receives another `role`. The dialog is still in the DOM for ~200 ms (the
   * closing animation), and the "Delete" button, which read `role.id`, with the second click of a double click sent
   * `DELETE /roles/<another role>` — a deletion nobody confirmed (probe: after `DELETE /roles/3`
   * came `DELETE /roles/2`). The same under an open dialog if the list was re-read without the selected role.
   */
  const [target, setTarget] = useState<{ readonly id: number; readonly code: string }>({
    id: role.id,
    code: role.code,
  });

  const close = (): void => {
    setAction(null);
    setCode('');
    remove.reset();
  };

  const done = async (message: string): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: ['roles'] });
    close();
    showDone(message);
  };

  const clone = useMutation({
    mutationFn: () =>
      apiFetch<RoleIdResponse>(`/api/v1/roles/${role.id}/clone`, {
        method: 'POST',
        body: JSON.stringify({ code: code.trim() } satisfies RenameRoleRequest),
      }),
    onSuccess: () => done(t('security.roleCloned')),
    onError: showApiError,
  });

  const rename = useMutation({
    mutationFn: () =>
      apiFetch<void>(`/api/v1/roles/${role.id}/code`, {
        method: 'PUT',
        body: JSON.stringify({ code: code.trim() } satisfies RenameRoleRequest),
      }),
    onSuccess: () => done(t('security.roleRenamed')),
    onError: showApiError,
  });

  // ⚠ There is deliberately no `onError`, and `handled` tells the safety net
  // (`app/queryClient.ts`) so: the refusal is shown by the dialog itself. "The role is in use"
  // is a substantive answer, and repeating the same request would change nothing.
  const remove = useMutation<void, Error, number>({
    meta: { handled: true },
    mutationFn: (roleId) => apiFetch<void>(`/api/v1/roles/${roleId}`, { method: 'DELETE' }),
    onSuccess: () => done(t('security.roleDeleted')),
  });

  const usage = roleUsage(remove.error);
  const open = (next: Action): void => {
    setCode(next === 'rename' ? role.code : '');
    if (next === 'delete') setTarget({ id: role.id, code: role.code });
    setAction(next);
  };

  const triggers =
    placement === 'header' ? (
      role.isBuiltIn ? (
        <Button variant="default" onClick={() => open('clone')} data-testid="role-clone">
          {t('security.cloneAsCustom')}
        </Button>
      ) : (
        <Menu shadow="md" position="bottom-end" withinPortal>
          <Menu.Target>
            <Button variant="default" data-testid="role-more">
              {t('security.roleMore')}
            </Button>
          </Menu.Target>
          <Menu.Dropdown>
            <Menu.Item onClick={() => open('rename')}>{t('security.renameRole')}</Menu.Item>
            <Menu.Item onClick={() => open('clone')}>{t('security.cloneRole')}</Menu.Item>
            <Menu.Divider />
            <Menu.Item color="statusError" onClick={() => open('delete')}>
              {t('common.delete')}
            </Menu.Item>
          </Menu.Dropdown>
        </Menu>
      )
    ) : null;

  return (
    <>
      {triggers ?? (
      <Group gap="xs" mt="xs" wrap="nowrap">
        <Button size="xs" variant="subtle" onClick={() => open('clone')}>
          {t('security.cloneRole')}
        </Button>
        {!role.isBuiltIn && (
          <>
            <Button size="xs" variant="subtle" onClick={() => open('rename')}>
              {t('security.renameRole')}
            </Button>
            <Button size="xs" variant="subtle" color="statusError" onClick={() => open('delete')}>
              {t('common.delete')}
            </Button>
          </>
        )}
      </Group>
      )}

      <Modal
        opened={action === 'clone' || action === 'rename'}
        onClose={close}
        title={`${t(action === 'rename' ? 'security.renameRole' : 'security.cloneRole')} · ${role.code}`}
      >
        <TextInput
          label={t('security.newRoleCode')}
          value={code}
          onChange={(event) => setCode(event.currentTarget.value)}
          data-autofocus
        />
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={close}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={code.trim().length === 0 || code.trim() === role.code}
            loading={clone.isPending || rename.isPending}
            onClick={() => (action === 'rename' ? rename.mutate() : clone.mutate())}
          >
            {t('common.save')}
          </Button>
        </Group>
      </Modal>

      <Modal opened={action === 'delete'} onClose={close} title={`${t('common.delete')} · ${target.code}`}>
        {remove.error === null ? (
          <Text size="sm">{t('security.deleteRoleConfirm', { code: target.code })}</Text>
        ) : (
          <Alert color="statusWarning" title={t('security.roleDeleteRefused')}>
            {/* ⛔ `X-08`: here used to be `remove.error.message` — the raw `detail`
                of the server. Now only the localized one (`problemText`); without it
                the refusal heading and the badges below already say what is in the way. */}
            {problemText(remove.error).detail !== null && (
              <Text size="sm">{problemText(remove.error).detail}</Text>
            )}
            {usage !== null && (
              <Group gap="xs" mt="xs">
                <Badge color="statusWarning">
                  {t('security.roleAssignments')}: {usage.assignments}
                </Badge>
                <Badge color="statusWarning">
                  {t('security.grants')}: {usage.grants}
                </Badge>
                {usage.approvalSteps > 0 && (
                  <Badge color="statusWarning">
                    {t('security.roleApprovalSteps')}: {usage.approvalSteps}
                  </Badge>
                )}
                {usage.periodAccessRules > 0 && (
                  <Badge color="statusWarning">
                    {t('security.rolePeriodAccessRules')}: {usage.periodAccessRules}
                  </Badge>
                )}
              </Group>
            )}
          </Alert>
        )}
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={close}>
            {t('common.cancel')}
          </Button>
          {/* ⛔ After a refusal there is no "delete" button anymore: a retry would give the same
              answer. First remove the assignments and grants. */}
          {remove.error === null && (
            <Button
              color="statusError"
              loading={remove.isPending}
              onClick={() => {
                // ⛔ B145: a dialog that is closing (still in the DOM) and a request in flight are not deleted a second time.
                if (action !== 'delete' || remove.isPending) return;

                remove.mutate(target.id);
              }}
            >
              {t('common.delete')}
            </Button>
          )}
        </Group>
      </Modal>
    </>
  );
}
